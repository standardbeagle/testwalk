# first.py <name> <test,test> <command...>   seconds until the command tells the first of these tests as failed; stops it there.
# Failures of other tests are printed too: agnt had flaky ones, and they don't count as the break.
import json, os, re, signal, subprocess, sys, time

name, wanted, start = sys.argv[1], set(sys.argv[2].split(',')), time.monotonic()
run = subprocess.Popen(sys.argv[3:], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors='replace', start_new_session=True)
others, first = [], None
for line in run.stdout:
    at, line = round(time.monotonic() - start, 1), re.sub(r'\x1b\[[0-9;]*m', '', line)
    if line.startswith('{"event":'):
        event = json.loads(line)
        test = event.get('name') if event['event'] in ('fail', 'failed') else None
    else:
        told = re.match(r'--- FAIL: (\S+)', line)
        test = told and told[1]
    if test and test.split('/')[0] in wanted:
        first = at, test
        break
    if test:
        others.append((at, test))
if first:
    os.killpg(run.pid, signal.SIGKILL)
run.wait()
print(name, *(first or ('the break was not found',)), 'others before it:', others or 'none')
sys.exit(0 if first else 1)
