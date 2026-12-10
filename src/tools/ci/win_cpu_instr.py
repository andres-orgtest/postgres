#!/usr/bin/env python3
#
# Convert a tracerpt XML dump of Microsoft-Windows-Kernel-Process process
# start/stop events into one CSV row per process, and print the CPU cycles
# used per executable.
#
# Usage: win_cpu_instr.py proc.xml processes.csv

import collections
import csv
import sys
import xml.etree.ElementTree as ET

NS = '{http://schemas.microsoft.com/win/2004/08/events/event}'

xml_path, csv_path = sys.argv[1:3]

procs = []
by_key = {}
last_by_pid = {}
fields_seen = {}


def num(v):
    if v is None or v == '':
        return 0
    return int(v, 16) if v.startswith('0x') else int(v)


def image(v):
    return (v or '?').replace('/', '\\').rsplit('\\', 1)[-1].lower()


for _, el in ET.iterparse(xml_path):
    if el.tag != NS + 'Event':
        continue
    eid = el.findtext(NS + 'System/' + NS + 'EventID')
    data = {d.get('Name'): d.text
            for d in el.iterfind(NS + 'EventData/' + NS + 'Data')}
    el.clear()
    if eid not in ('1', '2'):
        continue
    fields_seen.setdefault(eid, sorted(data))
    pid = data.get('ProcessID')
    key = (pid, data.get('CreateTime'))
    if eid == '1':
        p = {'pid': num(pid), 'ppid': num(data.get('ParentProcessID')),
             'image': image(data.get('ImageName')),
             'create': data.get('CreateTime'), 'exit': '',
             'exit_code': '', 'cycles': 0, 'read_ops': 0, 'write_ops': 0,
             'read_kb': 0, 'write_kb': 0, 'hard_faults': 0,
             'have_start': 1, 'have_stop': 0}
        procs.append(p)
        by_key[key] = p
        last_by_pid[pid] = p
    else:
        p = by_key.get(key) or last_by_pid.get(pid)
        if p is None or p['have_stop']:
            p = {'pid': num(pid), 'ppid': '',
                 'image': image(data.get('ImageName')),
                 'create': data.get('CreateTime'), 'have_start': 0}
            procs.append(p)
        p.update({'exit': data.get('ExitTime'),
                  'exit_code': data.get('ExitCode'),
                  'cycles': num(data.get('CPUCycleCount')),
                  'read_ops': num(data.get('ReadOperationCount')),
                  'write_ops': num(data.get('WriteOperationCount')),
                  'read_kb': num(data.get('ReadTransferKiloBytes')),
                  'write_kb': num(data.get('WriteTransferKiloBytes')),
                  'hard_faults': num(data.get('HardFaultCount')),
                  'have_stop': 1})
        if p['image'] == '?':
            p['image'] = image(data.get('ImageName'))

cols = ['pid', 'ppid', 'image', 'create', 'exit', 'exit_code', 'cycles',
        'read_ops', 'write_ops', 'read_kb', 'write_kb', 'hard_faults',
        'have_start', 'have_stop']
with open(csv_path, 'w', newline='') as f:
    w = csv.DictWriter(f, cols, restval='', extrasaction='ignore')
    w.writeheader()
    w.writerows(procs)

for eid, fields in sorted(fields_seen.items()):
    print('event {} fields: {}'.format(eid, ' '.join(fields)))

mhz = None
try:
    import winreg
    k = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                       r'HARDWARE\DESCRIPTION\System\CentralProcessor\0')
    mhz = winreg.QueryValueEx(k, '~MHz')[0]
except Exception:
    pass

agg = collections.defaultdict(lambda: [0, 0, 0])
for p in procs:
    a = agg[p['image']]
    a[0] += 1
    a[1] += p.get('cycles') or 0
    a[2] += 0 if p.get('have_stop') else 1
total = sum(a[1] for a in agg.values()) or 1

print('{} processes, {} without stop event, {:.3e} cycles{}'.format(
    len(procs), sum(a[2] for a in agg.values()), total,
    ' (~{:.0f} CPU-s at {} MHz)'.format(total / (mhz * 1e6), mhz)
    if mhz else ''))
print('{:<28} {:>8} {:>6} {:>12} {:>12} {:>8}'.format(
    'image', 'procs', '%cyc', 'cycles', 'cyc/proc', 'running'))
for name, (n, cyc, running) in sorted(agg.items(), key=lambda x: -x[1][1])[:40]:
    print('{:<28} {:>8} {:>6.1f} {:>12.3e} {:>12.3e} {:>8}'.format(
        name, n, 100.0 * cyc / total, cyc, cyc / n, running))
