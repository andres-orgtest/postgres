// Show what makes processes write the NTFS journal ($LogFile) themselves,
// i.e. wait for it, and what issues disk flushes, in an ETL trace recorded
// with journal.wprp.  Print the number of journal writes and disk flushes by
// issuing process, and the most common stacks issuing them, with symbols
// resolved via _NT_SYMBOL_PATH.  Stacks are reduced to their kernel frames
// and the innermost user mode frames, so that the same file system path
// reached from different callers counts once.
//
// Usage: etl_journal trace.etl

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Windows.EventTracing;
using Microsoft.Windows.EventTracing.Disk;
using Microsoft.Windows.EventTracing.Symbols;

class Program
{
	const int UserFrames = 4;

	class Count
	{
		public long N, Bytes;
	}

	static void Add<T>(Dictionary<T, Count> d, T key, long bytes)
	{
		if (!d.TryGetValue(key, out Count c))
			d[key] = c = new Count();
		c.N++;
		c.Bytes += bytes;
	}

	// The frames of a stack, innermost first, one per line.
	static string Frames(IStackSnapshot stack)
	{
		if (stack == null)
			return "(no stack)";

		var frames = new List<string>();
		int user = 0;

		foreach (var f in stack.Frames)
		{
			// kernel addresses are negative
			if (f.Address.Value >= 0 && ++user > UserFrames)
				break;
			frames.Add((f.Image?.FileName ?? "?") + "!" + (f.Symbol?.FunctionName ?? "?"));
		}
		return string.Join("\n", frames);
	}

	static int Main(string[] args)
	{
		var settings = new TraceProcessorSettings { AllowLostEvents = true };

		using (ITraceProcessor trace = TraceProcessor.Create(args[0], settings))
		{
			var pendingDisk = trace.UseDiskIOData();
			var pendingSymbols = trace.UseSymbols();

			trace.Process();

			pendingSymbols.Result.LoadSymbolsForConsoleAsync(
				SymCachePath.Automatic, SymbolPath.Automatic).GetAwaiter().GetResult();

			var totals = new Dictionary<string, Count>();
			// by kind and process, then by stack
			var stacks = new Dictionary<string, Dictionary<string, Count>>();

			foreach (IDiskActivity io in pendingDisk.Result.Activity)
			{
				string kind;

				if (io.IOType == DiskIOType.Flush)
					kind = "flush";
				else if (io.IOType == DiskIOType.Write &&
						 (io.Path ?? "").EndsWith(@"\$LogFile", StringComparison.OrdinalIgnoreCase))
					kind = "journal write";
				else
					continue;

				string proc = io.IssuingProcess?.ImageName ?? "?";
				long bytes = io.IOType == DiskIOType.Write ? io.Size.Bytes : 0;
				string key = $"{kind,-13}  {proc}";

				Add(totals, $"{kind,-13}  disk {io.Disk}  {proc}", bytes);
				if (!stacks.TryGetValue(key, out var byStack))
					stacks[key] = byStack = new Dictionary<string, Count>();
				Add(byStack, Frames(io.InitializeStack), bytes);
			}

			Console.WriteLine($"{args[0]}\n\njournal writes and disk flushes by disk and issuing process:");
			foreach (var kv in totals.OrderBy(kv => kv.Key.Substring(0, 13)).ThenByDescending(kv => kv.Value.N))
				Console.WriteLine($"{kv.Value.N,8} {kv.Value.Bytes / 1048576.0,8:F1} MB  {kv.Key}");

			Console.WriteLine("\nmost common stacks, innermost frame first:");
			foreach (var g in stacks.OrderByDescending(g => g.Value.Values.Sum(c => c.N)).Take(12))
			{
				Console.WriteLine($"\n=== {g.Key}: {g.Value.Values.Sum(c => c.N)} in {g.Value.Count} distinct stacks");
				foreach (var s in g.Value.OrderByDescending(s => s.Value.N).Take(g.Key.EndsWith("System") ? 3 : 6))
				{
					Console.WriteLine($"--- {s.Value.N} times, {s.Value.Bytes / 1048576.0:F1} MB");
					Console.WriteLine("    " + s.Key.Replace("\n", "\n    "));
				}
			}
		}
		return 0;
	}
}
