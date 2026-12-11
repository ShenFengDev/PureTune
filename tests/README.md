# PureTune 回归检查

环境要求：Windows、.NET 10 SDK。以下命令在仓库根目录执行。

```powershell
dotnet build CloudLitePlayer/CloudLitePlayer.csproj -c Release
dotnet run --project tests/ProtocolChecks/ProtocolChecks.csproj -c Release
dotnet run --project tests/PlaybackChecks/PlaybackChecks.csproj -c Release
dotnet run --project tests/TaskbarChecks/TaskbarChecks.csproj -c Release
```

`ProtocolChecks` 使用内存 HTTP 处理器及注入的 DNS、连接工厂，覆盖七档网易云音质、EAPI 加密载荷和 PC 身份、经典接口实际发送的码率顺序、服务端降档、试听与限流、5xx 有限回退、超时与主动取消、二维码候选会话隔离及登录票据、资料刷新与会话轮换，以及音频域名、地址、连接与逐跳重定向校验。检查不访问真实音乐服务或账号。

`PlaybackChecks` 复用生产代码中的播放准备流程、缓存键和 BASS 引擎，并以可控的 BASS 替身制造并发屏障。覆盖首播下载期间切换音质、按来源隔离同编号歌曲、会话与偏好变更后的缓存失效，以及等待引擎锁时取消或释放后仍试图提交音频的竞态。这类检查验证状态和并发契约，真实设备的解码与声音表现仍需实机试听。

`TaskbarChecks` 会打开并关闭临时 WPF 窗口，需要已解锁的 Windows 桌面及 DWM。它读取应用真实的播放/暂停图标资源并比较渲染像素，通过真实 HWND 消息观察原生 DWM 调用结果，覆盖封面切换、旧封面回调、三个按钮的回调、可见与最小化状态的缩略图和实时预览、100 次消息提交后的 GDI 句柄释放、重复释放和销毁后消息。缩略图尺寸按当前机器的 DWM 限制动态探测；实时预览窗口为 600px，以容纳生产服务提交的 400px 位图。统计 GDI 前会等待 WPF 延迟绘图资源完成释放。

这些检查尚未验证真实账号登录、账号对应的音质权益或 Explorer 悬停预览的视觉效果。视觉验收时，播放歌曲并悬停 PureTune 的任务栏图标，确认封面下方显示上一首、播放/暂停、下一首；再最小化主窗口，重复切歌和暂停，确认封面、图标与播放状态同步。

网易云下载传输会固定连接到已验证的公网 DNS 地址，并逐跳检查重定向；原生 BASS 网络流使用自己的网络栈，当前只在交付播放地址时验证域名与 DNS，不等同于下载传输的连接固定能力。
