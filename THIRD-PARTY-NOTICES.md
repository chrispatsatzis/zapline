# Third-party notices

These are the components included in the Windows preview. The accompanying
`licenses` directory contains the license and notice files from the Windows
runtime and NuGet packages used to build it.

| Component | Version | License and notices |
| --- | --- | --- |
| .NET runtime and Microsoft .NET libraries | 10.0.15 | [MIT](licenses/dotnet-LICENSE.txt) and [.NET notices](licenses/dotnet-NOTICES.txt) |
| Avalonia | 12.2.1 | MIT, see below |
| Avalonia ANGLE native libraries | 2.1.27548.20260419 | [ANGLE license](licenses/Avalonia-ANGLE.txt) |
| CommunityToolkit.Mvvm | 8.4.2 | [MIT](licenses/CommunityToolkit-MVVM-LICENSE.md) and [toolkit notices](licenses/CommunityToolkit-MVVM-NOTICES.txt) |
| SkiaSharp and HarfBuzzSharp | 3.119.4 and 8.3.1.3 | [MIT](licenses/SkiaSharp-HarfBuzzSharp-LICENSE.txt) and [native component notices](licenses/SkiaSharp-HarfBuzzSharp-NOTICES.txt) |
| SharpCompress | 0.50.12 | [MIT](licenses/SharpCompress-LICENSE.txt), copyright Adam Hathcock |
| SQLitePCLRaw | 2.1.13 | [Apache 2.0](licenses/Apache-2.0.txt), copyright 2014–2024 SourceGear, LLC. SQLite itself is [public domain](https://www.sqlite.org/copyright.html). |
| MicroCom.Runtime | 0.11.7 | MIT, see below |
| Tmds.DBus.Protocol | 0.94.1 | MIT, see below |
| Velopack | 1.2.161 | MIT, see below, and [Velopack notices](licenses/Velopack-NOTICES.md) |
| ASP.NET Core runtime (local Cast relay) | 10.0.15 | [MIT](licenses/aspnetcore-LICENSE.txt) and [ASP.NET Core notices](licenses/aspnetcore-NOTICES.txt) |
| Google.Protobuf | 3.32.0 | [BSD 3-Clause](licenses/Google.Protobuf-LICENSE.txt) |
| Zeroconf | 3.7.16 | [MIT](licenses/Zeroconf-LICENSE.txt) |
| System.Reactive | 5.0.0 | [MIT](licenses/System.Reactive-LICENSE.txt) |

libmpv and the Vulkan loader are not part of Zapline's packages or releases. On first start, after you choose Download, Zapline
downloads them from their upstream publishers and checks them against the URLs, versions and SHA-256 hashes in
[`libmpv.lock.json`](https://github.com/chrispatsatzis/zapline/blob/main/lib/libmpv.lock.json). The README explains why
libmpv isn't redistributed.

## MIT notice

- Avalonia: Copyright 2013–2026 The AvaloniaUI Project
- MicroCom.Runtime: Copyright 2021 Nikita Tsukanov
- Tmds.DBus.Protocol: Copyright Tom Deseyn
- Velopack: Copyright Velopack Ltd.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the “Software”), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED “AS IS”, WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
