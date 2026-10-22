# SharpLabNext

[English](README.md) | 简体中文

SharpLabNext 是一个由 Catalog 驱动的 .NET 编译器与运行时工作台。语言服务、编译、
产物处理和执行分别位于独立的 Worker 边界后方，并通过紧凑的桌面端与移动端 Web
界面统一呈现。

仓库中的 [Catalog](profiles/catalog/catalog.json) 列出已安装的语言、工具链、输出、
reference set、运行时和已批准的兼容路径。它由 [profiles/versions.json](profiles/versions.json)
中的精确上游版本与源码身份以及各 worker 描述文件生成，见 [profiles/README.md](profiles/README.md)。

## 主要功能

- 支持 C#、Visual Basic、F#、G#、通过 DotCL 实现的 Common Lisp、PeachPie PHP、IL、
  实验性 x64 C++/CLI 和 J#，以及一个 MiniLang SDK 示例。
- 提供 Roslyn Stable、从源码构建的 Roslyn Main，以及原子绑定的实验性 C# 常量泛型
  工具链、运行时和 ILSpy 组合。
- 运行时覆盖 .NET Core 2.0 到 .NET 11 Preview、Wine 下的 Windows .NET 5-11、Wine
  下从 2.0 到 4.8 的全部 .NET Framework 版本、Mono 6.12、J# CLR 2.0 和常量泛型
  runtime。
- 根据所选 pipeline 的能力提供 Decompiled C#、IL、IL Verify、通过源码构建 JSIL
  生成的 JavaScript、AST、Explain、Run、带源码导航的紧凑型全用户方法 JIT 汇编、
  Execution Flow 和重写后的 Run IL。默认结果为 Decompiled C#。
- 桌面端默认 Monaco，紧凑/移动端默认 CodeMirror；用户可以手动切换，选择会持久化
  在浏览器本地。输入与结果代码共用可持久化的字体大小。
- 桌面端左右分屏，移动端上下分屏。
- LSP 3.17 与实时 operation 控制都使用 WebSocket。安全输出与 Run 使用不同的防抖
  时间；JIT 和 Execution Flow 仍由用户显式触发。
- 按语言保存浏览器本地工作区，支持多文件编辑；语义 token、诊断、补全、Hover、
  Signature Help 和 Code Action 由各语言 capability manifest 决定。
- 使用规范的 SharpLabNext v3 分享格式，并只读导入 SharpLab v1/v2 与旧 Gist。
  GitHub OAuth 和已认证 Gist 写入为可选功能。
- 由一个 `docker buildx bake` 构建图生成全部镜像，每个 release 目录都记录 Compose
  与身份校验使用的精确本地 image ID。

## 支持的语言与运行时

这里列出当前 Catalog 实际提供的精确版本。新旧运行时都是 playground 有意保留的正式
能力，用于比较行为、验证兼容性和测试回归，不会因为版本较旧而降低支持等级。更新
[profiles/versions.json](profiles/versions.json) 后，精确补丁版本也会随之变化。

当前范围从 .NET Core 2.0 和 .NET Framework 2.0 开始，到 .NET 11 Preview 和
.NET Framework 4.8 为止。当前 Catalog 尚未定义 .NET Core/.NET Framework 1.x 或
.NET Framework 4.8.1 profile。

DotCL 目前使用 .NET 10 reference set，可在 Linux .NET 10 或 Wine 下的 Windows CoreCLR
.NET 10 中运行；这不意味着它可路由到下文列出的每个 runtime。

### 语言与工具链

| 语言 | 工具链 | 当前版本与范围 |
| --- | --- | --- |
| C# | `roslyn-stable`、`roslyn-main`、`roslyn-stable-netfx48`、`roslyn-const-generics` | Roslyn Stable 5.6.0、Roslyn Main 5.10.0（`83ca1a6465bb`）、下列全部 .NET/.NET Framework reference set，以及原子绑定的实验性常量泛型 profile。 |
| Visual Basic | `roslyn-stable`、`roslyn-main`、`roslyn-stable-netfx48` | Roslyn Stable/Main LSP、AST，以及面向下列 .NET 和 .NET Framework reference set 的 managed PE。 |
| F# | `fsharp-stable` | FSharp.Compiler.Service 43.12.204、LSP/Build、AST、源码顺序与 managed PE。 |
| G# | `gsharp-stable`、`gsharp-legacy-0.3.8` | 默认 G# 0.3.33，并保留固定的 0.3.8 兼容 profile；两者均生成 managed PE/PDB。 |
| Common Lisp | `dotcl-stable` | DotCL 0.1.26 在 .NET 10 上将源码编译为 managed FASL；支持 `dotnet:new` 与 `dotnet:invoke`，不支持动态 NuGet/Quicklisp 加载、LSP、JIT ASM、Execution Flow 和 Rewritten Run IL。 |
| PHP | `peachpie-stable` | PeachPie 1.1.13 diagnostics 与 managed PE；目前不声明完整 PHP LSP 能力。 |
| IL | `mobius-ilasm-stable` | ILSense 0.1.0 语义服务和隔离的 Mobius.ILasm 0.1.0 managed PE 编译。 |
| C++/CLI | `msvc-cppcli-netfx48` | 实验性 x64 MSVC 19.51 `/clr`，生成真实 .NET Framework 4.8 mixed PE；支持 Compile Check、聚焦后的 IL/Decompiled C# 与 Wine Run。 |
| J# | `vjc-jsharp20` | Visual J# 2.0 Second Edition（2.0.50727.937），生成 AMD64 CLR 2.0 managed executable，提供聚焦后的 IL/Decompiled C# 和专用 Wine Run。 |
| MiniLang | `minilang-stable` | 1.0.0 SDK/conformance 示例，输出 CIL。 |

### 原生 .NET 运行时 - Linux x64

下列每一行都已安装且健康；每个标准 .NET 版本也有对应的编译 reference set。

| 运行时 | 精确版本 | 运行时能力 |
| --- | --- | --- |
| .NET Core 2.0 | 2.0.9 | Run |
| .NET Core 2.1 | 2.1.30 | Run |
| .NET Core 2.2 | 2.2.8 | Run |
| .NET Core 3.0 | 3.0.3 | Run |
| .NET Core 3.1 | 3.1.32 | Run |
| .NET 5 | 5.0.17 | Run |
| .NET 6 | 6.0.36 | Run、JIT ASM |
| .NET 7 | 7.0.20 | Run、JIT ASM |
| .NET 8 | 8.0.29 | Run、JIT ASM |
| .NET 9 | 9.0.18 | Run、JIT ASM |
| .NET 10 | 10.0.10 | Run、JIT ASM、Inspection、Execution Flow |
| .NET 11 Preview | 11.0.0-preview.6.26359.118 | Run、JIT ASM、Inspection、Execution Flow |

### Wine 9.0 下的 .NET 运行时 - Linux x64

这些 profile 在 Wine 中运行 Windows x64 runtime。.NET Core 2.x 和 3.x 的
Windows/Wine 定义作为历史版本保留，但目前没有安装，也不会出现在可选择列表中；对应的
原生 Linux runtime 仍可用。

| 运行时 | 精确版本 | 运行时能力 |
| --- | --- | --- |
| .NET 5 / Wine | 5.0.17 | Run |
| .NET 6 / Wine | 6.0.36 | Run |
| .NET 7 / Wine | 7.0.20 | Run、JIT ASM |
| .NET 8 / Wine | 8.0.29 | Run、JIT ASM |
| .NET 9 / Wine | 9.0.18 | Run、JIT ASM |
| .NET 10 / Wine | 10.0.10 | Run、JIT ASM |
| .NET 11 Preview / Wine | 11.0.0-preview.6.26359.118 | Run、JIT ASM |

### Wine 9.0 下的 .NET Framework - Linux x64

C# 和 Visual Basic 为表中的每个版本提供对应的 managed reference set。C++/CLI 仅支持
.NET Framework 4.8；J# 使用下方单独列出的 CLR 2.0 runtime。

| .NET Framework | CLR 代际 | 运行时能力 |
| --- | --- | --- |
| 2.0 | CLR 2 | Run、JIT ASM |
| 3.0 | CLR 2 | Run、JIT ASM |
| 3.5 | CLR 2 | Run、JIT ASM |
| 4.0 | CLR 4 | Run、JIT ASM |
| 4.5 | CLR 4 | Run、JIT ASM |
| 4.5.1 | CLR 4 | Run、JIT ASM |
| 4.5.2 | CLR 4 | Run、JIT ASM |
| 4.6 | CLR 4 | Run、JIT ASM |
| 4.6.1 | CLR 4 | Run、JIT ASM |
| 4.6.2 | CLR 4 | Run、JIT ASM |
| 4.7 | CLR 4 | Run、JIT ASM |
| 4.7.1 | CLR 4 | Run、JIT ASM |
| 4.7.2 | CLR 4 | Run、JIT ASM |
| 4.8 | CLR 4 | Run、JIT ASM |

### 其他运行时

| 运行时 | 版本 | 能力 | 说明 |
| --- | --- | --- | --- |
| Mono / Linux x64 | 6.12.0.182 | Run、JIT ASM | 使用 .NET Framework 4.8 managed reference set。 |
| Const Generics Runtime | 锁定的原子 profile | Run、JIT ASM、Inspection | 必须与常量泛型编译器、reference set 和 artifact processor 匹配。 |
| Visual J# / CLR 2.0 / Wine 9.0 | J# 2.0.50727.937 | Run | 专用 x64 J# runtime，不等同于通用 .NET Framework 2.0 profile。 |

### 输出与兼容性

当前可路由输出包括：所有已安装语言的 Compile Check；C#、Visual Basic 和 F# 的 AST；
C# 的 Explain；MiniLang 的 Generated IL；兼容 managed assembly 的 IL、Decompiled C#
和 IL Verify；通过源码构建 JSIL processor 生成的 JavaScript；Run；紧凑型全用户方法
JIT ASM；Execution Flow；以及 pipeline 声明所需能力时的 Rewritten Run IL。默认输出为
Decompiled C#。

可用性由完整的语言、工具链、reference set、artifact processor、输出和运行时选择共同
解析。运行时具备某项能力，不代表每个 producer 都能使用它。例如 Framework 4.8 runtime
可以为兼容 managed artifact 提供 JIT ASM，但 C++/CLI 本身不声明 JIT ASM 或
instrumentation。

`roslyn-stable-netfx48` 复用唯一锁定的 Roslyn Stable 版本，让 C# 和 Visual Basic 针对
2.0 到 4.8 的独立校验 Framework reference assembly 编译，并输出 IL-only framework
PE；Run/JIT 由单独的 Wine runtime 容器负责。

J# 路径只支持 x64，固定调用 Framework64 `vjc.exe /platform:x64`；用户程序集必须是
AMD64 PE32+、IL-only，且不能带 32-bit-required/preferred 标志。Visual J#、.NET
Framework 安装器和 MSVC/C++ build 资产使用独立许可，不属于本仓库 BSD 许可范围。
接受许可后构建的镜像并不会自动获得公开再分发权；把镜像发布到 GitHub Release 前，
必须逐项确认适用许可。

## 工作台与传输

两种编辑器共享同一个 workspace store。编辑器类型、字体大小和非当前语言工作区保存
在浏览器 `localStorage` 中，不会写入分享 URL 或 Gist。切换语言时会恢复该语言的
文件与正确后缀，不会把不兼容的工作区直接带入另一种语言。

两种编辑器都使用 `Ctrl+Space` 打开补全。CodeMirror 在补全列表处于活动状态时，
会优先使用 `Tab` 接受候选项，之后才回退到缩进。可用时，高亮使用服务器返回的语义
token；词法 grammar 仅作为 fallback。

`/api/v1/operations/ws` operation WebSocket 承载 selection resolution、Start、
Cancel、State 和可恢复的事件订阅。LSP session 同样使用 WebSocket。大型不可变结果
文档继续通过普通 HTTP 下载。

## 隔离模型

- Gateway 不加载编译器、反编译器、运行时或 Docker SDK 类型。
- Roslyn、F#、G#、PeachPie、IL 和 J# 的生产 Build 在各自 Toolchain Worker 内受限的
  短命子进程中执行。DotCL（reader evaluation、宏和编译期 form）与 MSVC C++/CLI（Wine
  下的 cl.exe）则在 Runtime Supervisor 新建的 compiler container 中执行；该容器无网络、
  不含服务密钥、使用只读根文件系统和固定资源限制。
- JSIL 在独立的非 root Worker 中读取不可变 managed artifact，并为每次转换启动受限
  的短命 Mono 子进程；服务端不会执行生成的 JavaScript。
- Run 与 JIT 只能在 Runtime Supervisor 管理的 Linux 容器中执行；容器无网络、使用
  只读根文件系统、丢弃全部 capability、启用 `no-new-privileges`、
  校验过的 seccomp policy，并限制 CPU、内存、PID 和输出。
- 普通 CoreCLR job 使用非 root 用户。Wine/.NET Framework profile 是明确记录的
  容器内 root 例外，只开放有界的可执行 tmpfs，不访问宿主文件系统、设备或 Docker socket。
- 默认启用运行时容器复用，但仅限同一个 operation WebSocket 内兼容且串行的 Run/JIT。
  WebSocket 断开、浏览器刷新，或语言/工具链/reference/output/runtime/pipeline 发生
  变化时会释放该 generation。HTTP Run/JIT 仍为一次性 create-run-remove。
- 生产 pipeline 接受请求前会校验 artifact、Worker、reference set 和 runtime/JIT
  身份。

## 环境要求

| 用途 | 要求 |
| --- | --- |
| 宿主构建与测试 | `global.json` 选择的 .NET SDK 10.0.301 最低基线，并允许前滚到更新的 .NET 10 feature band |
| 前端 | 系统 Node.js `>=24 <25` 与 npm `>=11 <12` |
| 完整本地环境 | Docker Desktop，或 Docker Engine + Docker Compose v2 |
| Release 镜像构建 | Docker BuildKit 0.13 或更高版本，并支持 `buildx bake` |
| 生产宿主机 | Linux x64、Docker Engine、Compose v2 |

宿主命令直接使用系统安装的 .NET SDK、Node.js 和 npm。Dockerfile 中的版本只属于
可复现镜像构建输入，不表示要在宿主机重复安装一套工具。

构建只要求经过审核的 `third_party/ILSense` 源码文件已经存在。

## 快速启动

### 构建入口

| 入口 | 职责 |
| --- | --- |
| `eng/build.ps1` / `eng/build.sh` | 在宿主机执行 locked restore、构建解决方案，并运行前端 `npm ci`、lint 和构建。传入 `-SkipFrontend` / `--skip-frontend` 可跳过前端。 |
| `eng/test.ps1` / `eng/test.sh` | 先生成 reference set，再运行 `dotnet test` 和前端测试。 |
| `eng/release.ps1` / `eng/release.sh` | 构建、测试、发布、构建全部 Docker 镜像，并写出可直接部署的 release 目录。 |
| `eng/pack.ps1` / `eng/pack.sh` | 打包 SDK NuGet 包。 |

### 构建镜像

通常直接用 `eng/release.ps1` 构建全部内容。只重建单个镜像时，先发布宿主项目
（`dotnet msbuild eng/publish.proj` 会把所有随产品发布的 .NET 项目发布到
`artifacts/publish`，约 15 秒；release 脚本还会生成 `artifacts/reference-sets`），
再用仓库根目录的 `docker-bake.hcl` 运行 Bake：

```powershell
docker buildx bake -f docker-bake.hcl -f artifacts/versions.bake.json -f profiles/generated/workers.bake.json <target 或 group>
```

`artifacts/versions.bake.json` 是 `profiles/versions.json` 外包一层
`{"variable":{"V":{"default":<versions.json>}}}`。可用的 group 有 `services`、
`runtimes`、`wine` 和 `const-generics`；默认构建全部。变量 `PREFIX`（默认
`sharplabnext`）、`TAG`（默认 `content`，与仓库中的 profile 和 Compose 默认值一致）和 `ACCEPT_MICROSOFT_LICENSES` 按 Bake 常规方式设置。

镜像只 `COPY` 宿主机已发布的输出，因此源码变化后 BuildKit 层缓存只会重建受影响的薄层。
开销大的源码构建（常量泛型 runtime 和 Roslyn、.NET 6-9 的 checked JIT、.NET Framework
安装）是独立阶段，只有对应的 `profiles/versions.json` 输入变化时才会重建。常量泛型
runtime 的冷构建耗时很长。这些阶段要留在缓存里，BuildKit 需要足够的保留空间：在 Docker
daemon 配置中把 `builder.gc.defaultKeepStorage` 设为至少 `150GB`（Docker Desktop：
Settings > Docker Engine，或 `~/.docker/daemon.json`）；默认的 20GB 会在完整构建中把它们清掉。

`profiles/versions.json` 是外部输入唯一需要人工维护的文件：带 digest 的基础镜像，每个
.NET runtime 的版本、commit、URL 和 SHA-512，reference pack，Wine 快照，Framework
安装器，以及 G#、DotCL、JSIL、常量泛型 fork 和 MSVC 等工具链源码。NuGet 包版本仍在
`Directory.Packages.props` 中。例如升级 .NET 11 preview，修改它在 `versions.json`
中的条目，运行 `dotnet run --project src/Tools/SharpLabNext.Generator` 刷新 `profiles/`
和 `deploy/compose.yaml`（包括各 worker 用来核对镜像内编译器的版本固定），然后重新构建。
CI 会以 `--check` 运行生成器。

### 许可输入

镜像包含 Microsoft .NET Framework 可再发行组件、Visual J# 2.0 和 MSVC（由 msvc-wine 的
`vsdownload.py` 按 Visual Studio Build Tools 许可下载），因此 release 与 Bake 构建都必须
显式接受许可（`-AcceptMicrosoftLicenses`，Bake 则设置 `ACCEPT_MICROSOFT_LICENSES=yes`）。

两份精确文件通过 Git LFS 保存，必须以展开后的实体字节存在：

- `.NET Framework 2.0 x64`：
  `eng/prerequisites/dotnet-framework-2.0/NetFx64.exe`（用于预填 Winetricks 的 `dotnet20`）
- `Visual J# 2.0 Second Edition x64`：
  `eng/prerequisites/visual-jsharp-2.0-se-x64/vjredist64.exe`

其他所有 Microsoft 安装器（3.5 SP1 的 `dotnetfx35.exe`、NDP451、NDP47、Visual Studio
manifest 和 NDP48 developer pack）都在镜像构建期间从 Microsoft 公开地址下载，并按
`profiles/versions.json` 中记录的 SHA-256 校验。没有宿主机下载步骤。

### 发布

在宿主机构建并测试，然后构建全部镜像并写出 release：

```powershell
.\eng\release.ps1 -AcceptMicrosoftLicenses [-Tag <tag>] [-ImagePrefix sharplabnext] [-SkipTests]
```

```bash
./eng/release.sh --accept-microsoft-licenses [--tag <tag>] [--image-prefix sharplabnext] [--skip-tests]
```

脚本依次执行宿主机构建与测试、发布所有随产品发布的 .NET 项目、生成 reference set，
并运行 `docker buildx bake`。构建图包含服务与 Worker；.NET Core 2.0 到 .NET 11 和 Mono
的 Linux runtime；Windows .NET 5-11 的 Wine runtime；一个 .NET Framework 镜像（2.0 到
4.8 每个版本使用独立的 Wine prefix）；以及 J#、C++/CLI 和常量泛型镜像。随后
`eng/tools/write-release.cs` 写出 `artifacts/release/<tag>/`，其中包含：

- `compose.yaml`
- `.env`：记录每个镜像引用及其本地 image ID，供 Compose 以及 Gateway 与 Runtime
  Supervisor 的身份校验使用
- `runtime-profiles/*.json`：已填入 image ID 的 runtime profile

默认 tag 为 `yyyyMMdd-<12 位 git sha>`。

### 部署

在 `artifacts/release/<tag>` 中启动（发布步骤会在 `secrets/internal-service-token`
写入一份新的随机内部服务令牌；仓库中的 `deploy/secrets/internal-service-token` 只用于
本地和 CI 测试）。如果宿主机 Docker socket 的属组不是 0，在 `.env` 中加上
`DOCKER_GID=<socket 属组 ID>`，Runtime Supervisor 才能访问它。然后启动 Compose：

```powershell
docker compose up -d
```

镜像必须已存在于 Docker 宿主机（Compose 使用 `pull_policy: never`）。要部署到另一台
机器，需要连同 release 目录一起传输镜像（例如 `docker save` / `docker load`，或通过
`-ImagePrefix` 使用镜像仓库）。Runtime Supervisor 根据 `runtime-profiles` 按 image ID 创建
runtime 容器。

默认访问地址为 `http://127.0.0.1:8080/`。使用 `docker compose port gateway 8080`
可以查看实际映射到宿主机的端口。Docker Compose 会让当前 shell 的环境变量覆盖 release
中的 `.env`；复用旧部署使用过的 shell 时，应先删除过期的 `SHARPLABNEXT_*` 覆盖，或
明确更新为本次部署需要的值，再创建容器。

在当前部署目录停止环境，但保留 Artifact Store volume：

```powershell
docker compose down --remove-orphans
```

需要保留本地 Artifact Store 数据时，不要添加 `--volumes`。

### 前端开发

只迭代前端时，可以把 Vite 指向已部署的后端：

```powershell
$env:SHARPLABNEXT_DEV_API_TARGET = "http://127.0.0.1:8080"
npm --prefix frontend ci
npm --prefix frontend run dev
```

Vite 会在命令输出的本地地址提供前端，并把 HTTP 与 WebSocket API 代理到指定后端。

## 构建与测试

在宿主机构建前后端：

```powershell
./eng/build.ps1
```

```bash
./eng/build.sh
```

运行测试（除非传入 `-SkipBuild` / `--skip-build`，否则会先构建）：

```powershell
./eng/test.ps1
```

```bash
./eng/test.sh
```

已有就绪的 Compose 部署时，传入其 URL 即可额外运行完整与安全 Gateway smoke
（`eng/smoke/gateway-compose.cs --full/--security`）、运行时失败检查
（`eng/smoke/runtime-failures.cs`）以及针对该部署的 Playwright e2e：

```powershell
./eng/test.ps1 -SkipBuild -E2EBaseUrl http://127.0.0.1:8080
```

```bash
./eng/test.sh --skip-build --e2e-base-url http://127.0.0.1:8080
```

也可以单独校验 compatibility resolver：

```powershell
dotnet run --project src/Tools/SharpLabNext.CompatibilityCli -- validate
```

## 发布与部署

`eng/release.ps1` 与 `eng/release.sh` 会构建完整镜像集合并写出 `artifacts/release/<tag>/`
（参见[发布](#发布)与[部署](#部署)）。请从该目录部署，而不是直接使用 `deploy/` 下的
文件：其中的 `.env` 和 `runtime-profiles` 提供了 Compose、Gateway 与 Runtime Supervisor
启动时校验的镜像身份。

## 扩展 SharpLabNext

公开 SDK 包包括传输合同、Worker Host、语言/Artifact Worker SDK、conformance tests、
runtime profile schema，以及 `SharpLab.Runtime` 兼容 API。语言集成可以从
[`samples/Languages/SharpLabNext.SampleLanguage.Worker`](samples/Languages/SharpLabNext.SampleLanguage.Worker)
开始；运行时集成可以从
[`samples/Runtimes/dotnet-runtime-template`](samples/Runtimes/dotnet-runtime-template)
开始。

扩展仍需提供 capability manifest、Catalog 条目、获批的 compatibility edge、release
镜像身份和 conformance/security tests，但不需要在 Gateway 中加入编译器专用分派代码。

## 贡献

保持既有服务边界；行为变化时同步 capability/Catalog 合同；运行定向测试以及受影响的
conformance、compatibility、security 和浏览器测试。不得在 Runtime Supervisor 管理的
容器之外执行或 JIT 用户代码。

## 安全

每个 release 目录都在 `secrets/internal-service-token` 中带有自己的随机内部服务令牌；
如需替换，只能换成另一份随机密钥。仓库中的 `deploy/secrets/internal-service-token`
是公开的，只用于本地和 CI 测试，不得用于其他环境。GitHub OAuth 在配置外部 client secret 前保持禁用。Gateway 应放在可信
反向代理之后，不要暴露内部 Worker 网络，并保留项目提供的 seccomp/AppArmor 与资源限制。

仓库目前没有公布专用漏洞报告地址。在正式安全策略发布前，请不要在公开 issue 中提交
凭据或可直接利用的漏洞细节；应通过私有渠道联系仓库所有者。

## 许可证

SharpLabNext 自有代码采用 [BSD 2-Clause License](LICENSE)。第三方组件和复制的兼容
数据继续保留其原许可证与 notice；详见
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
