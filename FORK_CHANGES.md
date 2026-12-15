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

### 2. Google 翻译连接预热 / 按需预连、混排补救与响应边界保护

- **状态**：长期保留
- **意图与约束**：
  - 降低 `GoogleChrome`（`translate-pa.googleapis.com/v1/translateHtml`）与 `Google` 标准接口（`translate.googleapis.com/translate_a/t`）空闲断连后的首次截图翻译冷建连耗时，且严格仅对当前选中的 Google 服务发起无正文、无参数、无凭据的 `HEAD` 预热。
  - 保留并优化中英/混合语言文本的漏译补救能力（含繁转简时 `Google (Web)` 误报 `en` 边界、技术词元掩码、安全单从句 2-RTT 探针直拼复用与不安全场景 3-RTT 多语种并发重译）；提供仅限单次批次内的原文精确去重（不跨截屏缓存、完整保留 `DetectedLanguage.Vote` 票权与严格单源错误语义），并为流式读取响应体加上大小与超时上限。
- **关键改动范围**：
  - **后台保活与按需预连**：
    - `src/OverTranslate/Services/GoogleConnectionKeepAlive.cs`：保留 `GoogleChrome` 每 45 秒后台保活；新增带 35 秒冷却与并发去重的 `PreconnectAsync` / `RecordActivity`，按需为当前选中的 `Google`（`translate.googleapis.com/translate_a/t`）或 `GoogleChrome` 发起 3 秒超时的轻量 `HEAD` 预连（非 Google 引擎直接跳过）。
    - `src/OverTranslate/App.xaml.cs`、`src/OverTranslate/Services/TranslationService.cs`、`src/OverTranslate/Views/MainWindow.xaml.cs`：启动/退出管理保活循环；真实翻译成功后刷新活跃时间；自动翻译框选开始及非复用 OCR 开始前异步按需预连。
    - `PRIVACY.md`：披露 `Google (Beta)` 定时保活及 `Google (标准/Beta)` 按需 `HEAD` 预连行为，且不携带用户内容与凭据。
  - **混排补救、批内去重与响应体保护**：
    - `src/OverTranslate.Translation/Google/GoogleChromeTranslator.cs`：开启 `RescuesMixedScript => true`；添加 `Accept: application/json`；改用 `ResponseHeadersRead` 流式读取，限制最大响应 4 MiB（`MaxResponseBytes`）并由链接超时 token 覆盖整个响应体读取过程。
    - `src/OverTranslate.Translation/MixedScriptText.cs`：修复繁中标签译成简体后 `Google (Web)` 误报 `en` 导致漏触发混排补译的问题；在 `LatinClause` 中以 `[GeneratedRegex]` 掩码 URL、Windows/POSIX 路径、CLI 旗标并排除代码标识符以减少技术词元误触；新增 `TrySpliceProbe`，仅在单从句且边界与外文残留均可证明安全时直接复用第 2 轮探针译文跳过第 3 轮请求，其余场景安全回退原有 3-RTT 重译。
    - `src/OverTranslate.Translation/BatchTranslator.cs`：在分片发送前对同批非空白原文按 `Ordinal` 去重（保留首现顺序与空白原样，无跨截屏缓存），响应后回填全部原下标以保持 `DetectedLanguage.Vote` 权重、`Untranslated` 传播与第 1 节严格单源失败语义；混排补译同步去重共享 `Clause` 探针、优先走单从句 2-RTT 复用，多语种回退第 3 轮时改用 `Task.WhenAll` 并发重送并在部分语种失败时保留已成功结果。
- **对应测试**：
  - `src/OverTranslate.Tests/GoogleConnectionKeepAliveTests.cs`
  - `src/OverTranslate.Tests/GoogleTranslateHtmlProviderTests.cs`
  - `src/OverTranslate.Tests/MixedScriptRescueTests.cs`
  - `src/OverTranslate.Tests/BatchDedupTests.cs`
- **合并策略**：
  - 若上游修改了 `GoogleChromeTranslator` / `GoogleWebTranslator` 端点地址、请求协议、批处理或混排补译逻辑，需同步更新 `GoogleConnectionKeepAlive` 端点地址并评估融合；继续保留双谷歌按需预连、安全 2-RTT 探针复用、批内精确去重、响应体积/超时保护与严格单源原则。

---

### 3. 截图翻译全链路性能优化（OCR、背景修复、浮层排版与流程编排）

- **状态**：长期保留
- **意图与约束**：
  - 缩短截图翻译端到端等待时间（涵盖框选开窗、ONNX 识别、背景修复与源文本取色、浮层排版与底板模糊、以及重译复用），同时保持与上游等价的识别、翻译与视觉结果，不侵入实时翻译的保守 CPU 预算、空闲内存回收与修复颗粒纹理策略。
  - 严格遵守性能与准确率红线：ONNX 识别保持零精度退化与无外部张量依赖；`SmallKanaReread` 不提前滤除 `<0.6` 置信度；背景修复不合并双遍 `Hats`、保留 `Card()` / `FromRepaired` 契约与 `Bgra32` 羽化精度；仅通过不可变像素快照并发取色与修复，避免对同一 `Bitmap` 并发 `LockBits`；补齐端到端细粒度耗时日志以便排查慢阶段。
- **关键改动范围**：
  - **通用 ONNX 识别管线、会话生命周期与 OCR 复用/分组**：
    - `src/OverTranslate/Services/Ocr/OcrThreadBudget.cs`：新增 `ParallelLinesFor(logicalProcessors)`（4 核起并发，上限 6 以控制 ONNX CPU 内存池峰值），并配合单共享 `rec` 会话维持 `IntraOp <= 4` 以避免多行吞吐与实时单行退化。
    - `src/OverTranslate/Services/Ocr/OnnxFastRecognizer.cs`（新增）、`src/OverTranslate/Services/Ocr/OnnxOcrEngine.cs`：
      - 仅在截图路径（`RecognizeAsync`）按最宽框优先（LPT）并发识别，并通过自实现零依赖 SIMD（AVX/SSE）CTC argmax 与 `ArrayPool` 消除 `RapidOcrNet` 每步分配风暴；跳过 1:1 恒等检测重采样与 `unsafe` 拷贝转 `SKBitmap`；实时路径（`TryRecognizeAsync`）保持原有批量串行路径不变。
      - `det` 与 `rec` 会话统一启用 `ORT_ENABLE_ALL`、`ExecutionMode.ORT_SEQUENTIAL`、`InterOpNumThreads = 1` 及 `session.intra_op.allow_spinning = "0"`，保留 `IntraOpNumThreads <= 4`、单共享 `rec` 会话与 `det` 的 `EnableCpuMemArena = false`。
      - 移除未使用的 `cls.onnx` 方向分类器（`DoAngle = false`），直接托管共享 `TextDetector` 与按语言切换的 `TextRecognizer`；跨语言切换（`cjk` ↔ `korean` ↔ `cyrillic`）时保留共享 `det.onnx`，在空闲超时、`ReleaseNow()` 与 `Dispose()` 时释放全部 `det`/`rec`；冷加载用 `Task.WhenAll` 并行构造 `det` 与 `rec`（含部分失败清理），并将慢加载移出 `lock (_sync)`（单飞合并），避免阻塞 `SetKeepWarm`/`ReleaseNow`。
    - `src/OverTranslate/Services/Ocr/SmallKanaReread.cs`、`src/OverTranslate/Services/Ocr/TextInkMetrics.cs`：将小假名重读移至 `HorizontalLineEnds` / `TextScore` / `dashChars` 之后并增加 `CanMergeAnySmallKana` 剪枝与直方图底色采样；为 `TextInkMetrics` 补齐无损跨脚本守卫与 `unsafe` 像素扫描。
    - `src/OverTranslate/Services/Ocr/OnnxOcrEngine.cs`、`src/OverTranslate/Services/OcrService.cs`、`src/OverTranslate/Views/MainWindow.xaml.cs`：在开启「框选后自动翻译」且打开截屏选区前调用 `PreloadForCaptureAsync` 预加载或续期模型，不驱逐实时翻译保活模型。
    - `src/OverTranslate/Services/Ocr/CaptureOcrReuse.cs`、`src/OverTranslate/Services/Ocr/OcrTextBlockGrouper.cs`、`src/OverTranslate/Services/Ocr/SpeakerLineStart.cs`、`src/OverTranslate/Services/Ocr/TiltedOverlap.cs`：`CaptureOcrReuse` 扩为单次截屏会话内 8 槽位 LRU 并仅对识别等价的源语言组归一化（`ZH`↔`ZH-HANT`、`FR`/`DE`/`ES`/`IT`/`PT`、`RU`↔`UK`，保持 `JA`/`EN`/`KO`/`AUTO` 独立）；`OcrTextBlockGrouper` 增加惰性 `IsLooselySetProse`、单趟排序列扫描与 `prefixMaxBottom` 二分 Y 轴剪枝；`SpeakerLineStart` 全部正则迁至 `[GeneratedRegex]`；`TiltedOverlap` 增加 AABB/阈值快拒与面积缓存。
  - **背景修复、气泡底板与并发取色**：
    - `src/OverTranslate/Imaging/Inpaint.cs`、`src/OverTranslate/Imaging/Channels.cs`、`src/OverTranslate/Services/Realtime/CpuAdaptiveBackground.cs`、`src/OverTranslate/Services/Realtime/RealtimeCpuBackground.cs`：截图修复关闭无用颗粒合成（`addGrain: false`，实时路径保持 `true`）、`Structured` 非空瓦片并行、`RepairReduced` 裁剪至 `holes` 包围盒、消除交接层多余 `Bitmap.Clone` 改直通 `ImageBuffer`、`PadReplicate` 零填充整行拷贝与 `0.01f` 浮点修正。
    - `src/OverTranslate/Services/PixelWindow.cs`（新增 `CapturedFramePixels`）、`src/OverTranslate/Services/CaptureBackgroundColor.cs`、`src/OverTranslate/Services/TextLayers.cs`、`src/OverTranslate/Services/SourceTextColorSampler.cs`、`src/OverTranslate/Services/CaptureBubbleBackdrop.cs`、`src/OverTranslate/Services/CaptureBackdropReuse.cs`（新增）：单次 `LockBits` 生成不可变 BGR24 快照供背景修复与并行取色共享；`TextLayerReader.Enclosed` BFS 缓冲池化；`CaptureBubbleBackdrop.Plate` 增加线程安全缓存（上限 512）并优化倾斜/平坦度快路径；按与 `CaptureOcrReuse` 相同的键复用 `_lastBackdrop`。
  - **浮层排版测量与渲染托管**：
    - `src/OverTranslate/Layout/WrappedTextMeasure.cs`、`src/OverTranslate/Layout/AcrossInColumnsLayout.cs`、`src/OverTranslate/Views/Overlay/OverlayWindow.xaml(.cs)`、`src/OverTranslate/Views/Overlay/OverlayWindow.Annotation.cs`、`src/OverTranslate/Views/Capture/ScreenCaptureWindow.xaml(.cs)`：`FindLargestGroupedFontSize` 短路顺序修正、复用测量结果、缓存基线行高并升为离散二分；`AcrossInColumnsLayout.Fit` 跨轮缓存词宽/测量并改二分；`DrawBubbles` 拆三阶段将 `Plate`/`Card` 合成移入后台 `Parallel.For` 并暴露阶段只读耗时；`BuildDebugBoxes` 无调试框时入口早退；将 `IndicatorCanvas` 迁入不透明 `ScreenCaptureWindow` 托管且隐藏时停止旋转动画。
  - **截屏流程编排、工具栏开窗与细粒度日志**：
    - `src/OverTranslate/Services/BitmapInterop.cs`、`src/OverTranslate/Views/Capture/ScreenCaptureWindow.xaml.cs`：不透明全桌面截屏改用 `PixelFormats.Bgr32`；移除窗口持有 `CroppedBitmap` 消除双份 `ClonePixels`，改为按需单次 `CopySelectionBitmap()`（全复用重译时完全跳过裁切）。
    - `src/OverTranslate/Services/MangaModelOptions.cs`、`src/OverTranslate/Services/Ocr/Manga/MangaModelStore.cs`、`src/OverTranslate/Controls/MangaModelHintText.cs`、`src/OverTranslate/Views/Capture/ToolbarWindow.xaml.cs`：`HintFor` 横排与关提示时直接短路、竖排复用单次 `State`；`MangaModelStore` 为 `State`/`HasOtherVersion` 增加按路径版本失效的内存缓存；`MangaModelHintText` 去重渲染；`ToolbarWindow` 静态缓存选择器测宽并在同 DPI 时跳过 `Loaded` 二次定位。
    - `src/OverTranslate/Services/CaptureTranslationCoordinator.cs`（新增）、`src/OverTranslate/Views/MainWindow.xaml.cs`：自动翻译松手后先于 `EnterOverlayState` 启动后台推测 OCR 与按需预连；OCR 后单次 `LockBits` 三路并行翻译/背景修复/取色，翻译快速失败时立即取消辅助任务；去重 `ShowProcessing`（保持第 5 节统一 `"S.Main.Translating"` 文案）并在无调试框时早退 `ShowFilteredGroups`；摘要日志补齐 `enterOverlay`/`clone`/`colorSample`/`backdrop(reused)`/`showOverlay(layout/plate)` 细粒度耗时与 `provider`。
- **对应测试**：
  - `src/OverTranslate.Tests/CaptureOcrPerformanceTests.cs`
  - `src/OverTranslate.Tests/OnnxFastRecognizerTests.cs`
  - `src/OverTranslate.Tests/CaptureOcrReuseTests.cs`
  - `src/OverTranslate.Tests/SpeakerLineStartGroupingTests.cs`
  - `src/OverTranslate.Tests/TiltedOverlapTests.cs`
  - `src/OverTranslate.Tests/CaptureBubbleBackdropTests.cs`
  - `src/OverTranslate.Tests/SourceTextColorSamplerTests.cs`
  - `src/OverTranslate.Tests/CaptureBackgroundColorTests.cs`
  - `src/OverTranslate.Tests/OverlayLayoutPerformanceTests.cs`
  - `src/OverTranslate.Tests/CaptureFlowPerformanceTests.cs`
- **合并策略**：
  - 若上游改进 OCR 识别/预加载、背景修复、浮层排版或截屏流程，按 `AGENTS.md` 逐模块对比耗时、内存、视觉与结果一致性后决定采纳或最小融合；继续保持实时路径保守预算、单源约束与各性能红线。

---

### 4. 截图翻译自定义字体选择器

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

### 5. 截图翻译 OCR 阶段统一显示「翻译中」状态

- **状态**：长期保留
- **意图与约束**：
  - 截图翻译流程在 OCR 识别阶段即显示「翻译中」（`S.Main.Translating`），避免状态文案从「识别中」闪切到「翻译中」；纯识别复制文字场景仍保持默认「识别中」（`S.Main.Recognising`）。
- **关键改动范围**：
  - `src/OverTranslate/Views/MainWindow.xaml.cs`：OCR 识别辅助方法增加可选参数 `progressKey = "S.Main.Recognising"`，截图翻译调用处显式传入 `"S.Main.Translating"`。
- **对应测试**：无独立单元测试，合并后人工确认截图翻译与复制文字状态文案即可。
- **合并策略**：冲突时保留 `progressKey` 覆写。

---

### 6. 项目内自托管的本地 Velopack 打包工具缓存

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
dotnet test src/OverTranslate.slnx --configuration Release --filter "FullyQualifiedName~SelectedProviderRoutingTests|FullyQualifiedName~GoogleConnectionKeepAliveTests|FullyQualifiedName~GoogleTranslateHtmlProviderTests|FullyQualifiedName~BatchDedupTests|FullyQualifiedName~CaptureOcrPerformanceTests|FullyQualifiedName~OnnxFastRecognizerTests|FullyQualifiedName~CaptureOcrReuseTests|FullyQualifiedName~SpeakerLineStartGroupingTests|FullyQualifiedName~TiltedOverlapTests|FullyQualifiedName~OverlayLayoutPerformanceTests|FullyQualifiedName~CaptureFlowPerformanceTests|FullyQualifiedName~CaptureBubbleBackdropTests|FullyQualifiedName~SourceTextColorSamplerTests|FullyQualifiedName~CaptureBackgroundColorTests|FullyQualifiedName~MixedScriptRescueTests|FullyQualifiedName~CaptureTranslationFontTests|FullyQualifiedName~SettingsParsingTests|FullyQualifiedName~CaptureReframeTests|FullyQualifiedName~DictionaryLookupTests|FullyQualifiedName~EngineProtocolTests|FullyQualifiedName~LookupProtocolTests|FullyQualifiedName~TranslationCancellationTests|FullyQualifiedName~ToolbarLabelPanelTests"

# 再跑完整测试集
dotnet test src/OverTranslate.slnx --configuration Release
```

### 5. 收尾更新本清单

- 更新顶部「上次同步上游基线」与「上次同步合并提交」；
- 核对 `.github/workflows/release.yml` 中 `velopack` 版本是否变动（对应第 6 节）；
- 将确认由上游完整替代的条目移入「已退役的历史定制」或删除；融合方案同步更新保留差异与理由。
