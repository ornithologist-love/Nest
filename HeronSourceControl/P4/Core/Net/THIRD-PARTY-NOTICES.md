# 第三方依赖与许可

本文件记录 `HeronSourceControl.Perforce` 引入的第三方组件、版本锁定依据与许可处理方式。

## p4api.net（Perforce Helix Core C/C++ API 的 .NET 绑定）

- 包 ID：`p4api.net`
- 锁定版本：`2026.1.299.3959`
- 上游：<https://www.perforce.com/downloads/helix-core-api-net>
- 许可：BSD-3-Clause 系（Perforce Software, Inc.），包内同时包含捆绑组件的声明（P4/P4API、OpenSSL、CDC File Transfer）
- 许可全文来源：包内 `LICENSE.txt`，构建时随输出复制到 `THIRD-PARTY/p4api.net-LICENSE.txt`，不在仓库内另存副本，避免与版本升级脱节

### 版本锁定依据

该版本提供 lib/net10.0 托管程序集和按平台选择的原生库，供 net11.0 的应用使用。

注意：该包的 `nuspec` 把目标框架组写成了 `.NETFramework8.0` / `.NETFramework10.0`（上游笔误），NuGet 实际按 `lib/<tfm>` 目录解析，构建无 NU1701 告警。升级该包时必须重新确认这一点。

### 原生依赖与体积

包内含 `p4bridge.dll`（Windows x64 约 12.2 MB、x86 约 9.4 MB）与 `libp4bridge.so` / `libp4bridge.dylib`（Linux / macOS）。

- 非 RID 构建下该包会同时投放 x64 与 x86 两份 Windows 原生库，合计约 21.6 MB。
- 本仓库宿主为 `win-x64`，因此默认不投放 x86 副本（见 csproj 的 `P4NetIncludeX86Bridge`，需要时置 `true`）。
- 托管程序集 `p4api.net.dll` 约 0.49 MB。
