# Fork 差异清单（相对上游 `Hon-Lu/OverTranslate`）

本文件记录本仓库（`isdzjfs/OverTranslate`）相对于上游（`Hon-Lu/OverTranslate`）的**行为意图、关键模块、自动化测试与合并策略**，用于在下次同步上游时快速判断冲突取舍、防止定制行为回退，并清理已被上游原生实现的旧改动。

- **上次同步上游基线**：`upstream/main` @ `5296cfb9`（PR #470）
- **上次同步合并提交**：`main` @ `5103ee47`
- **分叉专属维护文件**：`FORK_CHANGES.md`（本清单）、`AGENTS.md`（AI 代理自动维护规则，上游不存在）
- **维护原则**：只记录行为级意图与边界，不抄写代码级 diff；具体代码差异始终以 `git diff upstream/main..HEAD` 为准。

---

## 长期保留的定制行为

### 1. 严格单源翻译与查词（禁止静默重试、对冲与切换备用引擎）

- **状态**：长期保留
- **意图与约束**：
  - 翻译与可选词典查询**严格只发送到用户当前选中的服务**，绝不在后台对冲请求、自动重试或静默切换到其他引擎 / 备用域名。
  - 发生失败、超时或返回未译块（`Untranslated`）时，直接向用户展示错误并交由用户决定是否重试，而不是悄悄换源或粘贴未译文本。
- **关键改动范围**：
  - **核心路由与超时**：
    - 移除 `ResilientProvider`、`DictionaryLookupFallback`、`TranslationTiming.Hedge` / `Deadline`（仅保留 `TranslationTiming.Request = 10s`）。
    - `src/OverTranslate/Services/TranslationService.cs`：所有免费引擎入口统一走 `Selected(...) -> EngineProvider`；移除 `resilient` 参数与 `LastEngineUsage`；保留供单测注入依赖的 `internal` 构造函数。
    - `src/OverTranslate/Services/Providers/EngineProvider.cs`：作为所有免费引擎的统一包装器。
    - `src/OverTranslate/Services/DictionaryLookupPlan.cs`：仅返回当前选中引擎的自有词典（`Google`/`Google2` → `GoogleDictionary`，`Microsoft`、`Bing`、`Youdao` 对应各自词典），无自有词典的引擎返回 `null`，不再跨引擎回退查词。
  - **引擎层去除隐式重试 / 换节点**：
    - `src/OverTranslate.Translation/BatchTranslator.cs`：存在未返回译文的条目时直接抛 `TranslationEngineException`，不再局部重送。
    - `src/OverTranslate.Translation/Google/GoogleChromeTranslator.cs`：仅请求主域名 `translate-pa.googleapis.com`（移除区域备用域名 `translate-pa.us.rep.googleapis.com`）；API Key 被拒时不于当次请求内自动重试，而是记录 `_refusedKey` 并清空已存 Key，等下次用户请求再重新获取。
    - `src/OverTranslate.Translation/Lookup/GoogleDictionary.cs`：固定使用 `client=dict-chrome-ex`，移除 429 时切到 `gtx` 的重试逻辑。
    - `src/OverTranslate.Translation/Tencent/TranSmartTranslator.cs`：移除遇到 `busy` 时的自动延迟重试。
  - **UI 与错误暴露**：
    - 移除工具栏备用引擎徽章（`EngineBadge` / `EngineUsage`）及对应本地化键 `S.Toolbar.BackupBadge`、`S.Toolbar.BackupTooltip`：`ToolbarWindow.xaml(.cs)`、`CaptureReframe.cs`、`MainWindow.xaml.cs`、`Resources/Strings.{en,ja,ko,ru,zh-Hans,zh-Hant}.xaml`。
    - 在四个入口显式检查 `block.Untranslated` 并提示 `S.Error.NotTranslated`：`MainWindow.xaml.cs`（截图翻译及关闭过滤补译）、`TranslationPage.xaml.cs`、`QuickLookupWindow.xaml.cs`、`QuickTranslateFlow.cs`（拒绝自动粘贴未译文本）。
  - **文档与压测工具**：
    - `PRIVACY.md`：声明仅向用户所选服务发送翻译/词典请求，不静默回退。
    - `tools/OcrHarness/Program.cs`：移除 `ResilientProvider` 与备用徽章验证代码，`--xlate-test` 改为直测 `EngineProvider(new GoogleChromeTranslator(...))`。
- **对应测试**：
  - 新增：`src/OverTranslate.Tests/SelectedProviderRoutingTests.cs`
  - 删除：`src/OverTranslate.Tests/ResilientProviderTests.cs`
  - 调整：`CaptureReframeTests.cs`、`DictionaryLookupTests.cs`、`EngineProtocolTests.cs`、`LookupProtocolTests.cs`、`TranslationCancellationTests.cs`
- **合并策略**：
  - 若上游新增翻译引擎、查词源或重构 `TranslationService` / `BatchTranslator` / `DictionaryLookupPlan`，**采纳上游新引擎与协议修复，但保持单源直连、无隐式回退和无备用徽章的原则**，不要重新引入 `ResilientProvider` 或跨源 fallback。

---

### 2. Google Translate (Beta / Chrome) 连接预热保活、混排补救与响应边界保护

- **状态**：长期保留
- **意图与约束**：
  - 降低 `GoogleChrome`（`translate-pa.googleapis.com/v1/translateHtml`）空闲断连后的首次截图翻译等待时间。
  - 保留中英/混合语言文本的漏译补救能力，并为流式读取响应体加上大小与超时上限。
- **关键改动范围**：
  - **后台预热与保活**：
    - `src/OverTranslate/Services/GoogleConnectionKeepAlive.cs`：应用启动后启动后台循环；当常规或实时翻译选中 `GoogleChrome` 时，每 45 秒向 `/v1/translateHtml` 发送一次 3 秒超时的轻量 `HEAD` 探测（不携带正文、截图或 Key），切换其他引擎即跳过，断网/超时静默记录 Debug 日志，退出时取消。
    - `src/OverTranslate/App.xaml.cs`、`src/OverTranslate/Services/TranslationService.cs`：应用启动时启动、退出时取消并释放 `CancellationTokenSource`。
    - `PRIVACY.md`：披露预热 `HEAD` 请求行为及不携带用户内容。
  - **混排补救与响应体保护**：
    - `src/OverTranslate.Translation/Google/GoogleChromeTranslator.cs`：开启 `RescuesMixedScript => true`；添加 `Accept: application/json`；改用 `ResponseHeadersRead` 流式读取，限制最大响应 4 MiB（`MaxResponseBytes`）并由链接超时 token 覆盖整个响应体读取过程。
- **对应测试**：
  - `src/OverTranslate.Tests/GoogleConnectionKeepAliveTests.cs`
  - `src/OverTranslate.Tests/GoogleTranslateHtmlProviderTests.cs`
- **合并策略**：
  - 若上游修改了 `GoogleChromeTranslator` 的端点地址、请求协议或已原生开启 `RescuesMixedScript`，需同步更新 `GoogleConnectionKeepAlive.Endpoint` 并去除重复逻辑；继续保留保活与响应体积/超时保护。

---

### 3. 截图翻译自定义字体选择器

- **状态**：长期保留
- **意图与约束**：
  - 允许用户在「设置 → 外观」中指定截图翻译浮层使用的已安装系统字体，且将用户所选字体置于字体栈首位，保留上游按目标语言选择的默认字体栈作为缺字回退，兼顾横排测量/绘制与竖排绘制。
  - 已配置但手动编辑或后续卸载的字体仍保留在下拉框可见，不静默清空用户配置。
- **关键改动范围**：
  - `src/OverTranslate/Models/CaptureSettings.cs`：新增持久化属性 `FontFamily`（默认空字符串，表示沿用系统按目标语言选择）。
  - `src/OverTranslate/Services/CaptureTranslationFont.cs`：字体名称规范化与字体回退栈拼接（依托上游 `TranslatedTextFont.FamilyList`）。
  - `src/OverTranslate/Views/Overlay/OverlayWindow.xaml.cs`：横排与竖排译文渲染均改用 `CaptureTranslationFont.Resolve(...)`。
  - `src/OverTranslate/Views/Settings/SettingsPage.xaml(.cs)`：在外观区域增加 `CaptureFontFamilyBox`（含字体预览模板与大小写不敏感匹配）。
  - `src/OverTranslate/Resources/Strings.{en,ja,ko,ru,zh-Hans,zh-Hant}.xaml`：新增 `S.Settings.CaptureFont`、`S.Settings.CaptureFontDefault`、`S.Settings.CaptureFontHint`。
- **对应测试**：
  - `src/OverTranslate.Tests/CaptureTranslationFontTests.cs`
  - `src/OverTranslate.Tests/SettingsParsingTests.cs`
- **合并策略**：
  - 合并上游外观设置页或浮层字体逻辑时，保留 `CaptureSettings.FontFamily` 配置键与 `CaptureTranslationFont.Resolve` 调用；若上游未来原生提供截图译文字体选择，再评估迁移并退役本项。

---

### 4. 截图翻译 OCR 阶段统一显示「翻译中」状态

- **状态**：长期保留
- **意图与约束**：
  - 截图翻译流程在 OCR 识别阶段即显示「翻译中」（`S.Main.Translating`），避免状态文案从「识别中」闪切到「翻译中」；纯识别复制文字场景仍保持默认「识别中」（`S.Main.Recognising`）。
- **关键改动范围**：
  - `src/OverTranslate/Views/MainWindow.xaml.cs`：OCR 识别辅助方法增加可选参数 `progressKey = "S.Main.Recognising"`，截图翻译调用处显式传入 `"S.Main.Translating"`。
- **对应测试**：无独立单元测试，合并后人工确认截图翻译与复制文字状态文案即可。
- **合并策略**：冲突时保留 `progressKey` 覆写。

---

### 5. 项目内自托管的本地 Velopack 打包工具缓存

- **状态**：长期保留
- **意图与约束**：
  - 本地打包不再依赖外部并排目录 `..\velopack`，而是自动在项目内 `tools/.cache/` 下准备固定版本的 `Hon-Lu/velopack` fork 与官方 `vpk 1.2.0` vendor 文件，并校验 commit 与 `update.exe` SHA-256。
  - 不影响 CI：CI 依然显式传入 `-VpkPath`。
- **关键改动范围**：
  - `tools/prepare-velopack.ps1`（新增）：拉取固定分支 `fork/no-stub-1.2.0` 与 commit `823dd6b7d62444ee20e083bca0ab138862d53a48`，复用官方 `1.2.0` vendor 并编译 `net10.0` 版 `vpk.exe`（关闭 `NuGetAudit`）。
  - `publish-velopack.ps1`：未传 `-VpkPath` / `OVERTRANSLATE_VPK_PATH` 时先执行 `tools/prepare-velopack.ps1` 并提前校验 `vpk.exe`，再清理和构建 `Publish`。
  - `.gitignore`：忽略 `tools/.cache/`。
  - `docs/ops/PUBLISH.md`、`docs/ops/TEST-UPDATE-PRERELEASE.md`：同步本地打包前置条件与 `pwsh` 调用说明。
- **合并策略**：
  - 每次同步上游时检查 `.github/workflows/release.yml` 与 `publish-velopack.ps1`：若上游升级了 `Hon-Lu/velopack` 的分支、commit 或官方 `vpk` 版本，需同步更新 `tools/prepare-velopack.ps1` 中的固定版本号与 commit。

---

## 临时修复（上游合入后即可移除）

### T1. 修复 `MenuDropAlignment` 导致的工具栏提示框偏移

- **状态**：临时修复（适合向上游提 PR；若上游合入修复，先对比完整性后再决定是否退役）
- **意图与约束**：
  - 在触控/手写笔设备上 Windows 常将 `SystemParameters.MenuDropAlignment` 设为 `true`，导致 WPF `Popup` 的 `Placement="Relative"` 按右上角对齐，工具栏标签大幅左偏或贴死屏幕左边缘。
  - 改为 `Placement="Custom"` 配合固定返回 `(0, 0)` 的 `CustomPopupPlacementCallback`，始终以左上角对齐目标偏移并保留 DPI / `LayoutTransform` 缩放。
- **关键改动范围**：
  - `src/OverTranslate/Controls/ToolbarLabel.xaml(.cs)`
- **对应测试**：
  - `src/OverTranslate.Tests/ToolbarLabelPanelTests.cs`
- **合并策略**：若上游合入等效修复，先对照检查其是否完整覆盖 `MenuDropAlignment = true`、多 DPI 与 `LayoutTransform` 场景；若完整等价或更优则采纳上游并删除本条，否则保留我方实现或做最小增量融合。

---

## 已退役的历史定制（供回溯提交记录参考）

- **自建有道截图翻译与内置俄语 OCR 模型**（原提交 `d940fca3`）：上游已原生合入有道/腾讯翻译（PR #280）及按需下载俄语 OCR 语言包（PR #380 / #382），已于 `5103ee47` 同步时退役，无需恢复。
- **独立 ReVanced Google2 引擎实现**（原提交 `e7f4d0f7`、`afc0a7aa`）：上游已原生合入同端点的 `GoogleChromeTranslator`，已于 `5103ee47` 整合至上游类之上，仅保留上述第 1、2 节中的行为差异。

---

## 下次同步上游标准核对流程

### 1. 拉取上游并预判交集文件（合并前）

```powershell
git fetch upstream

# 查看上次同步以来上游新增了哪些提交
git log --oneline HEAD..upstream/main

# 找出“我改过”与“上游新改过”的交集文件（即使无文本冲突，也需检查逻辑冲突）
$base = git merge-base HEAD upstream/main
$mine = git diff --name-only "$base..HEAD"
$theirs = git diff --name-only "$base..upstream/main"
Compare-Object $mine $theirs -IncludeEqual -ExcludeDifferent
```

### 2. 同类实现对比择优与融合（合并时）

当上游新增了与我方定制或临时修复目标相同的实现时，按 `AGENTS.md` 中的择优规则处理：
- 从**正确性与边界覆盖、性能、体验细节、长期合并冲突成本**四个维度对比双方实现；
- 上游完整覆盖且不弱于我方 → 采纳上游并退役我方代码；
- 双方各有优势 → 优先以**上游架构为主干**、仅以最小侵入叠加我方独有优势（取长补短），并更新对应测试；
- 存在明显权衡或无法直接判断 → 列出「上游 / 保留我方 / 融合」对比请用户拍板后再实施。

### 3. 核对差异边界（合并后）

```powershell
# 对照本文件检查当前与上游的完整差异文件列表，确认无定制丢失、无无关改动残留
git diff --stat upstream/main..HEAD

# 查看本分支上的非合并定制提交
git log --first-parent --no-merges --oneline upstream/main..HEAD
```

### 4. 运行测试验证核心定制

```powershell
# 先跑定制核心回归测试
dotnet test src/OverTranslate.slnx --configuration Release --filter "FullyQualifiedName~SelectedProviderRoutingTests|FullyQualifiedName~GoogleConnectionKeepAliveTests|FullyQualifiedName~GoogleTranslateHtmlProviderTests|FullyQualifiedName~CaptureTranslationFontTests|FullyQualifiedName~SettingsParsingTests|FullyQualifiedName~CaptureReframeTests|FullyQualifiedName~DictionaryLookupTests|FullyQualifiedName~EngineProtocolTests|FullyQualifiedName~LookupProtocolTests|FullyQualifiedName~TranslationCancellationTests|FullyQualifiedName~ToolbarLabelPanelTests"

# 再跑完整测试集
dotnet test src/OverTranslate.slnx --configuration Release
```

### 5. 收尾更新本清单

- 更新顶部「上次同步上游基线」与「上次同步合并提交」；
- 核对 `.github/workflows/release.yml` 中 `velopack` 版本是否变动（对应第 5 节）；
- 将确认由上游完整替代的条目移入「已退役的历史定制」或删除；融合方案同步更新保留差异与理由。
