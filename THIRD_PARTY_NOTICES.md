# Coroxy third-party notices

Coroxy's original code is available under the BSD Zero Clause License (0BSD).
The license for Coroxy is in `LICENSE` in the source tree and `notices/Coroxy.txt` in the application.
Third-party components retain their respective licenses, copyright notices and conditions.
Keep their notices and license files with redistributed copies of the corresponding components.

## Bundled proxy

Coroxy runs `mitmdump` from [mitmproxy 12.3.2](https://github.com/mitmproxy/mitmproxy/releases/tag/v12.3.2)
as a separate process. Intel Macs use [mitmproxy 12.3.1](https://github.com/mitmproxy/mitmproxy/releases/tag/v12.3.1),
the last release with a prebuilt x86-64 macOS bundle. The Windows build bundles the executable and its selected runtime files.
The Ubuntu build extracts the standalone executable. The macOS build includes the upstream
`mitmproxy.app` bundle and runs the `mitmdump` executable inside it.

The notices below are reproduced from the upstream license files distributed with Coroxy.

### mitmproxy v12.3.2 and v12.3.1 (MIT)

[Upstream license](https://github.com/mitmproxy/mitmproxy/blob/v12.3.2/LICENSE) · `notices/mitmproxy.txt`

```text
Copyright (c) 2013, Aldo Cortesi. All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### mitmproxy_rs v0.12.16 and v0.12.15 (MIT)

[Upstream license](https://github.com/mitmproxy/mitmproxy_rs/blob/v0.12.16/LICENSE) · `notices/mitmproxy-rs.txt`

```text
Copyright (c) 2022, Fabio Valentini and Maximilian Hils

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Other bundled components

The following files are under `notices/` in the packages that include these components.

| Component | Notice or license file |
| --- | --- |
| CPython | `Python.txt` |
| OpenSSL | `OpenSSL.txt` |
| PyInstaller and its bootloader exception | `PyInstaller.txt` |
| .NET runtime for macOS and Ubuntu | `dotnet-LICENSE.TXT` and `dotnet-THIRD-PARTY-NOTICES.TXT` |
| Avalonia and SkiaSharp for macOS and Ubuntu | `Avalonia-LICENSE.txt` and `SkiaSharp-LICENSE.txt` |
| Noto Sans KR for macOS and Ubuntu | `NotoSansKR-LICENSE.txt` |

Some components carry additional licenses in the upstream runtime itself.
For Windows, see `runtime/_internal/`, including the package-specific `.dist-info`
directories and [certifi](https://github.com/certifi/python-certifi)'s public
[Mozilla CA bundle](https://www.mozilla.org/en-US/MPL/2.0/) in `certifi/cacert.pem`.
For macOS, retain the original files in the bundled `mitmproxy.app`.

The source repository records the upstream license URLs and checksums in
[build-notices.json](https://github.com/twoeater/coroxy/blob/main/build-notices.json).
[runtime-files.json](https://github.com/twoeater/coroxy/blob/main/runtime-files.json) lists the selected Windows runtime files.
[unix/packages.lock.json](https://github.com/twoeater/coroxy/blob/main/unix/packages.lock.json)
lists the .NET package versions and is distributed as `notices/nuget-packages.json`.
