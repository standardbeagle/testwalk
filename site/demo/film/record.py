"""Runs a shell command on a pseudo-terminal and keeps what it printed, with times: the film replays it as it came.

python3 record.py out.json 'command'   ->   {"command", "exit", "seconds", "out": [[seconds, text], ...]}
"""
import fcntl, json, os, pty, struct, subprocess, sys, termios, time

out, command = sys.argv[1], sys.argv[2]
master, slave = pty.openpty()
fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 40, 400, 0, 0))
start = time.monotonic()
child = subprocess.Popen(["bash", "-c", command], stdin=subprocess.DEVNULL, stdout=slave, stderr=slave, close_fds=True)
os.close(slave)
seen = []
while True:
    try:
        chunk = os.read(master, 65536)
    except OSError:  # the pseudo-terminal closes when the last writer does
        break
    if not chunk:
        break
    seen.append([round(time.monotonic() - start, 3), chunk.decode("utf-8", "replace").replace("\r\n", "\n")])
json.dump({"command": command, "exit": child.wait(), "seconds": round(time.monotonic() - start, 2), "out": seen}, open(out, "w"), ensure_ascii=False)
