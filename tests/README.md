# 回归测试

在仓库根目录运行（需要 .NET 10 SDK）：

```bash
dotnet test tests/StrmTool.Tests/StrmTool.Tests.csproj
```

测试直接引用插件项目，不需要启动 Jellyfin，也不会访问远程媒体。每个用例使用独立临时目录，结束后清理。

覆盖内容：

- 新配置及包含已移除旧字段的 XML 配置都能正常反序列化并保持默认值。
- 有效缓存读取保持只读，不修改原缓存文件；`.strm` 链接变更及含历史多余字段（如旧 `strmContentHash`）的缓存均可直接复用。
- 非法 JSON 与 `isValid` 不为 `true` 的坏缓存在两个读取接口均被拒绝并自动隔离为 `.bak`；缺少 `mediaStreams` 字段仅在媒体流读取接口（`TryGetCachedMediaStreams`）被拒绝并隔离，完整缓存读取接口（`TryGetFullCache` / `GetFullCacheAsync`）仍接受；`mediaStreams: []` 空数组在两个接口均被接受且不隔离。隔离后重新探测可正常覆盖重建。
- 重复读取及修改返回对象不会回写文件；并发读取不会覆盖新保存的探测数据。
- 导出缓存（`onlyIfMissing`）不会覆盖已有缓存，并发导出只写入一次。

- 路径遍历检查覆盖 Unix、Windows、URL 编码和合法查询参数。
- 媒体流合并保留外挂字幕/音轨、避免索引冲突，并同步默认视频流与字幕标志。
- 探测完成后，开启、禁用或绕过缓存均写回新探测的技术元数据。
- 批量查询包含音乐视频，提取任务并发进度保持单调。

这些是本地缓存、任务、媒体服务与配置回归测试，不替代 Jellyfin 集成测试或真实 NAS 压力测试。

配置页行为回归测试（Node.js，无需安装依赖）：

```bash
node --test tests/config-page.test.cjs
```

使用真实页面脚本和模拟 DOM/API，覆盖配置加载失败与重试、未保存修改保护、异步响应顺序、刷新延迟上限，以及保存失败重试。此验证不替代真实浏览器中的页面显示和 Jellyfin API 集成测试。
