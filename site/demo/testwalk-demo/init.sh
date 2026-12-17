# Sourced, hidden, at the start of the recording: a fresh copy of samples/members in /tmp/tw-demo/members,
# made a git repository so the fix shows as a diff.
rm -rf /tmp/tw-demo/members && mkdir -p /tmp/tw-demo && cp -r . /tmp/tw-demo/members && cd /tmp/tw-demo/members
rm -rf out __pycache__ result.json
git init -q && git add -A && git -c user.name=demo -c user.email=demo@example.com commit -qm sample
clear
