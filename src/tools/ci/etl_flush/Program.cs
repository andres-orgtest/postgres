// Summarize who causes synchronous writes in an ETL trace recorded with
// file_io.wprp: which processes request flushes (FlushFileBuffers() etc.),
// open files for write-through or unbuffered I/O, and issue the writes and
// flushes reaching the disks.  Writes the lazy writer issues are attributed
// to the System process.
//
// File names are shortened to patterns: the test name directories under
// testrun\ become *, and digits become #.
//
// Usage: etl_flush trace.etl

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

class Program
{
	// NtCreateFile() create options
	const int FILE_DIRECTORY_FILE = 0x1;
	const int FILE_WRITE_THROUGH = 0x2;
	const int FILE_NO_INTERMEDIATE_BUFFERING = 0x8;
	const int FILE_NON_DIRECTORY_FILE = 0x40;

	// IRP flags
	const int IRP_NOCACHE = 0x1;
	const int IRP_PAGING_IO = 0x2;

	class Count
	{
		public long N, Bytes;
	}

	// Number of events, and their bytes, by a key of several columns.
	class Table
	{
		readonly string title;
		readonly int[] widths;
		readonly Dictionary<string, Count> rows = new Dictionary<string, Count>();

		public Table(string title, params int[] widths)
		{
			this.title = title;
			this.widths = widths;
		}

		public void Add(long bytes, params string[] key)
		{
			string k = string.Join("  ", key.Select((s, i) => i < widths.Length ? s.PadRight(widths[i]) : s));

			if (!rows.TryGetValue(k, out Count c))
				rows[k] = c = new Count();
			c.N++;
			c.Bytes += bytes;
		}

		public void Print(int limit, bool byBytes = false)
		{
			Console.WriteLine($"\n{title}:");
			foreach (var kv in rows.OrderByDescending(kv => byBytes ? kv.Value.Bytes : kv.Value.N).Take(limit))
				Console.WriteLine($"{kv.Value.N,10} {kv.Value.Bytes / 1048576.0,10:F1} MB  {kv.Key}");
			if (rows.Count > limit)
				Console.WriteLine($"{"",10} {"",10}     ({rows.Count - limit} more)");
			Console.WriteLine($"{rows.Values.Sum(c => c.N),10} {rows.Values.Sum(c => c.Bytes) / 1048576.0,10:F1} MB  total");
		}
	}

	static string Pattern(string path)
	{
		if (string.IsNullOrEmpty(path))
			return "?";
		path = Regex.Replace(path, @"\\testrun\\[^\\]+\\[^\\]+\\", @"\testrun\*\*\", RegexOptions.IgnoreCase);
		return Regex.Replace(path, @"\d+", "#");
	}

	static int Main(string[] args)
	{
		var procName = new Dictionary<int, string>();
		// by FileObject, for the files opened during the trace
		var fileName = new Dictionary<ulong, string>();
		var fileMode = new Dictionary<ulong, string>();

		var creates = new Table("opens by process, kind and options", 16, 6);
		var syncCreates = new Table("write-through (wt) or unbuffered (nobuf) opens by process and file", 16, 8);
		var flushes = new Table("flush requests by process", 16);
		var flushFiles = new Table("flush requests by process and file", 16);
		var writes = new Table("write requests by process and kind", 16);
		var syncWrites = new Table("write requests other than cached and paging writes, by process, kind and file", 16, 12);
		var diskWrites = new Table("disk writes by disk, issuing process and kind", 6, 16);
		var diskWriteFiles = new Table("disk writes by disk, issuing process and file", 6, 16);
		var diskFlushes = new Table("disk flushes by disk and issuing process", 6);

		string Proc(int pid) =>
			pid == 4 ? "System" : procName.TryGetValue(pid, out string n) ? n : $"pid {pid}";

		string Name(ulong fileObject, string name) =>
			!string.IsNullOrEmpty(name) ? name : fileName.TryGetValue(fileObject, out string n) ? n : null;

		string IoKind(int irpFlags) =>
			(irpFlags & IRP_PAGING_IO) != 0 ? "paging" : (irpFlags & IRP_NOCACHE) != 0 ? "nocache" : "cached";

		using (var source = new ETWTraceEventSource(args[0]))
		{
			var kernel = source.Kernel;

			kernel.ProcessStartGroup += d => { procName[d.ProcessID] = Path.GetFileName(d.ImageFileName); };

			kernel.FileIOCreate += d =>
			{
				int opts = (int) d.CreateOptions;
				string mode = null;

				if ((opts & FILE_WRITE_THROUGH) != 0)
					mode = "wt";
				if ((opts & FILE_NO_INTERMEDIATE_BUFFERING) != 0)
					mode = mode == null ? "nobuf" : mode + "+nobuf";

				fileName[d.FileObject] = d.FileName;
				if (mode != null)
					fileMode[d.FileObject] = mode;
				else
					fileMode.Remove(d.FileObject);

				string kind = (opts & FILE_DIRECTORY_FILE) != 0 ? "dir" :
					(opts & FILE_NON_DIRECTORY_FILE) != 0 ? "file" : "either";
				creates.Add(0, Proc(d.ProcessID), kind, mode ?? "-");
				if (mode != null)
					syncCreates.Add(0, Proc(d.ProcessID), mode, Pattern(d.FileName));
			};

			kernel.FileIOClose += d =>
			{
				fileName.Remove(d.FileObject);
				fileMode.Remove(d.FileObject);
			};

			kernel.FileIOFlush += d =>
			{
				flushes.Add(0, Proc(d.ProcessID));
				flushFiles.Add(0, Proc(d.ProcessID), Pattern(Name(d.FileObject, d.FileName)));
			};

			kernel.FileIOWrite += d =>
			{
				string kind = IoKind(d.IoFlags);

				if (fileMode.TryGetValue(d.FileObject, out string mode))
					kind += "," + mode;
				writes.Add(d.IoSize, Proc(d.ProcessID), kind);
				if (kind != "cached" && kind != "paging")
					syncWrites.Add(d.IoSize, Proc(d.ProcessID), kind, Pattern(Name(d.FileObject, d.FileName)));
			};

			kernel.DiskIOWrite += d =>
			{
				string disk = $"disk {d.DiskNumber}";

				diskWrites.Add(d.TransferSize, disk, Proc(d.ProcessID), IoKind((int) d.IrpFlags));
				diskWriteFiles.Add(d.TransferSize, disk, Proc(d.ProcessID), Pattern(d.FileName));
			};

			kernel.DiskIOFlushBuffers += d => diskFlushes.Add(0, $"disk {d.DiskNumber}", Proc(d.ProcessID));

			source.Process();

			Console.WriteLine($"{args[0]}: {source.SessionDuration.TotalSeconds:F1}s, {source.EventsLost} events lost");
		}

		creates.Print(40);
		syncCreates.Print(40);
		flushes.Print(40);
		flushFiles.Print(60);
		writes.Print(40, true);
		syncWrites.Print(60, true);
		diskWrites.Print(40, true);
		diskWriteFiles.Print(60, true);
		diskFlushes.Print(40);
		return 0;
	}
}
