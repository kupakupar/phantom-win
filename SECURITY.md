# Security Policy

## Security Model & Hard Boundaries

PhantomWin is designed around **fail-closed, process-isolated desktop automation**:

1. **Untrusted Window Data**: All text, titles, control names, automation IDs, and OCR results read from third-party windows are treated strictly as untrusted data, never as executable instructions.
2. **Process Isolation**: `PhantomWin.Host` owns all policy evaluation, confirmation tokens, zero-intrusion guards, and audit logs. `PhantomWin.Worker` and its `--mode browser-host` process execute UIA, WGC capture, WinRT OCR, Win32 messaging, and CDP in isolated restartable subprocesses.
3. **UIPI & Elevation Fail-Closed**: Targets whose integrity level is higher than the current process, or cannot be determined (`IntegrityLevel.Unknown`), are unconditionally rejected (`ERR_UIPI_ELEVATED`).
4. **Password & Sensitive Control Protection**: Controls with `ES_PASSWORD` style (`0x0020`), `EM_GETPASSWORDCHAR`, or UIA `IsPassword=true` are unconditionally blocked (`ERR_SENSITIVE_TARGET`) across UIA, Win32Msg, CDP, and DirectFallback.
5. **Cross-Session & Secure Desktop Rejection**: Non-matching WTS sessions and secure desktops (`Winlogon`, `Screen-saver`, `Disconnect`) are rejected (`ERR_OTHER_SESSION_OR_DESKTOP`).
6. **Launch Target Hardening (`launch_app`)**: Hard-denied system/credential processes, script hosts (`cmd.exe`, `powershell.exe`, `pwsh.exe`, `mshta.exe`, `wscript.exe`, `msiexec.exe`, etc.), and dangerous script/installer file associations (`.bat`, `.ps1`, `.vbs`, `.msi`, `.msp`, `.jar`, `.py`, `.appref-ms`, etc.) are blocked regardless of policy mode.
7. **Managed Browser Origin Allowlist (`launch_managed`)**: Managed Chromium instances require explicit `allowedOrigins` or `allowedHostPatterns` and re-validate live document/frame authorization before and after every CDP action.
8. **Zero-Intrusion & No-Double-Dispatch**: Already-dispatched Tier 2 actions, guard violations (`ERR_GUARD_BLOCKED`), postcondition failures, and `ERR_TARGET_HUNG` timeouts never escalate to Tier 4 foreground input.

## Reporting a Vulnerability

If you discover a security vulnerability, **do not** open a public issue with exploit details. Instead, please report it privately via GitHub Security Advisories on [kupakupar/phantom-win](https://github.com/kupakupar/phantom-win/security/advisories/new) with:

- Affected component and file/tool name
- Minimal reproduction steps and Windows build version
- Potential impact (e.g., UIPI bypass, password leakage, allowlist escape, arbitrary command execution)

We aim to acknowledge reports promptly and release fixes with regression tests.
