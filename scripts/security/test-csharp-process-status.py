#!/usr/bin/env python3
"""Exercise the C# runner's actual native supervisor and preload on Linux."""
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SECURITY = ROOT / "services/execution/runners/csharp-runner/security"


class ProcessStatusTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)
        folder = Path(cls.tmp.name)
        cls.supervisor = folder / "supervisor"
        cls.preload = folder / "sandbox.so"
        cls.program = folder / "program"
        flags = ["gcc", "-O2", "-Wall", "-Wextra", "-Werror"]
        subprocess.run(flags + [str(SECURITY / "process_status.c"), "-o", str(cls.supervisor)], check=True)
        subprocess.run(flags + ["-shared", "-fPIC", str(SECURITY / "sandbox_preload.c"), "-o", str(cls.preload)], check=True)
        source = folder / "program.c"
        source.write_text(r'''
#include <signal.h>
#include <string.h>
#include <sys/resource.h>
#include <unistd.h>
int main(int argc, char **argv) {
    struct rlimit lim;
    if (argc != 2 || getrlimit(RLIMIT_CPU, &lim) || lim.rlim_cur != 1 || lim.rlim_max != 1) return 70;
    if (!strcmp(argv[1], "spin")) for (;;) {}
    if (!strcmp(argv[1], "sleep")) { sleep(2); return 0; }
    if (!strcmp(argv[1], "kill")) { raise(SIGKILL); return 71; }
    if (!strcmp(argv[1], "exit137")) return 137;
    if (!strcmp(argv[1], "exit200")) return 200;
    if (!strcmp(argv[1], "interrupt")) { raise(SIGINT); return 72; }
    return 0;
}
''')
        subprocess.run(flags + [str(source), "-o", str(cls.program)], check=True)

    def launch(self, mode, via_pty=False):
        args = [str(self.supervisor), str(self.preload), str(self.program), mode]
        if via_pty:
            args = ["script", "-qefc", "exec " + shlex.join(args), "/dev/null"]
        env = dict(os.environ, TASKFORGE_SUBMISSION="1", TASKFORGE_SANDBOX_PROFILE="managed",
                   TASKFORGE_LIMIT_CPU_SECONDS="1")
        env.pop("LD_PRELOAD", None)
        return subprocess.run(args, env=env, stdin=subprocess.DEVNULL, capture_output=True, timeout=15).returncode

    def test_cpu_limit_is_distinct_from_waiting(self):
        self.assertEqual(self.launch("spin"), 200)
        self.assertEqual(self.launch("sleep"), 0)

    def test_exit_codes_and_unexplained_kill_cannot_spoof_cpu_limit(self):
        self.assertEqual(self.launch("exit137"), 211)
        self.assertEqual(self.launch("exit200"), 211)
        self.assertEqual(self.launch("kill"), 201)
        self.assertEqual(self.launch("interrupt"), 202)

    @unittest.skipUnless(shutil.which("script"), "util-linux script unavailable")
    def test_pty_preserves_trusted_supervisor_status(self):
        self.assertEqual(self.launch("spin", via_pty=True), 200)
        self.assertEqual(self.launch("exit200", via_pty=True), 211)


if __name__ == "__main__":
    unittest.main(verbosity=2)
