"""Simulate Desktop retiring a short-lived stdio transport and its Windows job."""

import ctypes

from support import Harness, TIMEOUT


class JobTests(Harness):
    def test_discovery_job_teardown(self):
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateJobObjectW.restype = ctypes.c_void_p
        job = kernel.CreateJobObjectW(None, None)
        if not job:
            raise ctypes.WinError(ctypes.get_last_error())
        self.addCleanup(kernel.CloseHandle, ctypes.c_void_p(job))
        discovery = self.start(modern=True, job=job)
        self.mcp(discovery, "tools/list")
        if not kernel.TerminateJobObject(ctypes.c_void_p(job), 1):
            raise ctypes.WinError(ctypes.get_last_error())
        discovery.wait(TIMEOUT)
        self.accept()
        other = self.start()
        self.status(other)
        self.assert_standby()
