# Vendored CLI binaries

These binaries are bundled into WeChatExporter releases so the app does not
depend on a separate `wx-cli` GitHub repository at build time.

| Path | Platform | Notes |
|------|----------|-------|
| `macos/wx-cli` | macOS universal（x86_64 + arm64） | Built from pandorafuture/wx-cli (open-source Rust, main HEAD ≥ v0.7.4) for both Apple targets and lipo-merged: native on Intel Macs **and** Apple Silicon. Key extraction accepts WeChat 4.1.7 and newer (allowlist removed upstream; 4.1.12+ included). |
| `windows/wx.exe` | Windows x64 | Built from `jackwener/wx-cli-again` v0.8.1 (Apache-2.0, release asset `wx-windows-x86_64.exe`, sha256 `0d787163…9562c4`). Supports WeChat 4.1+ **and 4.2.x** (XOR-obfuscated `WCDB.Config.Cipher` key scan + multi-process scan; 4.2.1.11 verified upstream in wx-cli-again#14). Replaces the old 2025-08 closed-source jackwener/wx-cli binary (upstream DMCA'd). |

`scripts/bundle_wx_cli.sh` and `windows/scripts/bundle_wx_cli.ps1` copy from here first.
