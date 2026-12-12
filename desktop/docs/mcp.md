# Windows MCP 接口

## 对等网状同步与自动传递授权

同步架构已升级为参考 Syncthing 的**去中心化对等网状同步**（详见[对等网状同步设计](../../docs/mesh-sync.md)）：默认直接采用对等网状模式，移除“同步组 / 主 PC / 协调者”及全局对等同步开关，所有参与同步的机器默认共享同一套数据；接入网络中任意一台设备即自动获得全网所有设备的授权与连接能力，同时每台设备可独立开启或关闭与指定对端的同步开关。移除已退役的 `sync_groups` 兼容包装后，含文件夹封面在内的完整工具集为 **59 个**（开发版与正式 NativeAOT 一致）。

## 外观和主题色

- `get_appearance` 不接受参数，返回本机的 `mode`、`color` 和 `palettes`。每种配色包含标识、当前语言名称以及浅色和深色模式下的十六进制色值。
- `set_appearance` 至少提供一项。显示模式 `mode` 支持 `system`、`light`、`dark`。主题色 `color` 支持 `pine`（默认松绿）、`ocean`、`iris`、`rose`、`amber`、`graphite`。省略的设置保持原值。与“设置 → 外观和窗口”使用相同的本机设置，立即更新所有窗口并保存，不同步到其他设备。
- 例如 `set_appearance` 传入 `{"color":"iris","mode":"dark"}` 即切换为深色鸢紫，返回格式与 `get_appearance` 相同。

## 无打扰窗口控制与离屏截图

曲库侧栏的加号与欢迎页共用添加文件夹流程，自动化仍用 `add_folder`。只读 `get_diagnostics.mainLayout` 的 `libraryAddFolderVisible` 说明侧栏入口是否可见，`libraryHeaderVisible` 说明歌曲列表标题区是否可见，`libraryHeaderCompact` 说明当前是否采用仅图标的播放操作。窗口未创建时仍返回 `created=false`。输入 Schema 保持无参数，不触发导航或修改布局。


- `settings_window`：支持 `open`（可选 `section` 如 `"同步"`、`scrollY` 滚动纵向偏移、`activate` 默认 `false` 不抢占桌面焦点）、`status`、`capture`（通过 Avalonia `RenderTargetBitmap` 将当前设置窗口无打扰渲染保存为临时目录或应用数据目录下的 PNG 截图，省略 `path` 时自动生成临时 `.png` 路径）、`close`。所有响应统一返回当前 `open`、`selectedSection`、全部已注册分区列表 `sections` 及滚动边界 `scrollY` / `scrollMaxY` / `viewportHeight`；传入未知 `section` 直接拒绝报错。
- `capture_window`：无需操作鼠标键盘、不改变焦点也不要求窗口未被遮挡，直接通过 Avalonia `RenderTargetBitmap` 截取真实运行中的窗口：
  - `target`：`"main"`（默认，截取主窗口）或 `"settings"`（截取设置窗口；若未打开会自动以 `activate=false` 打开）；
  - `section` / `scrollY` / `closeAfter`：仅 `target="settings"` 支持，可一步切换分区、滚动到指定位置截图并在结束后自动关闭窗口；
  - `path`：可选，严格限制为系统临时目录或 `AppPaths.DataDir` 目录内的 `.png` 文件（采用带目录分隔符的前缀校验，省略时自动生成临时路径）；
  - `scale`：可选 DPI 缩放倍率（`0.5`–`3.0`，默认窗口当前 `RenderScaling`）。

- `sync_peers`：
  - `list`：返回最多 32 个脱敏对端，包含 `source`（`paired` / `mesh`）、`introducedBy`、`authorized`、`syncEnabled`、端点及最近状态（绝不输出 `token` 或 `meshKey`）。
  - `pair(invitation)`：配对并接入网状网络，自动采纳网络密钥并引入全网目录中的其他 PC（新引入设备自动授权且默认 `syncEnabled=false`，直连配对默认 `syncEnabled=true`）。
  - `set_sync(peerId, enabled)`：开启或关闭与指定设备的同步；打开自动引入设备的开关后首次连接自动完成 `mesh_challenge` + `mesh_auth` 换取持久凭证，无需再次扫码。
  - `sync(peerId?)`：立即对指定对端或全部已开启同步的对端执行 `mesh_gossip`、CRDT 个人数据增量拉推及学习数据同步。
  - `forget(peerId)`：移除本机出站连接记录（不删音乐）。
  - `revoke(deviceId)`：撤销设备并向全网广播撤销墓碑。
- `sync_mesh`：`status` / `sync(peerId?)`（默认始终启用，无全局 `pause`/`resume` 开关；按对端控制请使用 `sync_peers.set_sync`），返回对等网状状态（`mode="mesh"`, `deviceId`, `meshId`, `head`, `registers`, `peerCount`, `syncEnabledPeerCount`, `revokedCount`, `clockAheadMs`, `peers`）。
- `sync_collections`：`list` 返回本机自动共享的 `localRoots`、各对端缓存的 `remoteRoots` 和本地 `bindings`；`roots(peerId)` 实时读取指定对端的共享曲库；`bind(peerId, rootId/collectionId, folderId)` 将对端共享目录绑定到本机曲库（同一本机目录允许关联共享同一 `collectionId` 的多台对端）；`unbind(mappingId)` 解绑已暂停映射。
- 已移除旧 `sync_groups` 工具及旧同步组 `GroupJournal`/`GroupReplica` 实现；LAN capabilities 公布 `meshSyncProtocol=1`、`meshAuthProtocol=1`、`deviceId`、`platform`、`pin`。

## Syncthing 兼容增强与局域网自动发现

接入共享库 `JeekTools.Sync` 后，文件同步在保留 JeekMusic 特有机制（`mtime_then_size_then_last_edit` / `FileEditTimes` 保持内嵌歌词封面修改时间不变、`LanFileSyncStore.Audio` 音频段复用、CUE 依赖及 Windows 句柄锚定事务）的基础上，新增：

- `.stfolder` 根目录哨兵（自动创建或复用 Syncthing 的 `.stfolder`，丢失时触发 `folder_marker_missing` 熔断，防止空目录误删对端）与 `.stignore` 规则兼容。
- 跨重启持久化监控版本号（`lan-watch-state.json`），避免重启后无变更全量扫描。
- 零空闲流量的按需 UDP 局域网自动发现（`service="jeekmusic"`，UDP 47821 + 组播 `239.255.74.75`，`ReuseAddress` 与 JeekPhoto 共存，按证书指纹前缀过滤，手机仅在缓存 IP 连接失败时探测并走严格 TLS 证书钉扎验证）。
- 按需文件指纹与原地重命名协议扩展（`file_fingerprint`、`file_rename`，原地重命名同步迁移 `FileEditTimes`），以及映射级同步方向（`send_receive` / `send_only` / `receive_only`）。
- `lan_sync_status` 兼容增加只读 `stSync` 字段（`stfolderCompatible`、`stignoreCompatible`、`persistentWatchRevision`、`fileRenameSupported`、`lanDiscovery`）、`idleEvictions` 与 `recentEvents`（保留最近 20 条脱敏拒绝/错误/驱逐/恢复事件并同步节流写入 `[lan]` 日志；成功鉴权连接另按每设备/来源 60 秒节流输出 `[lan] connected` 脱敏日志），`budgets` 的 TLS 握手与鉴权超时为 15 秒（`handshakeSeconds=15`、`authenticationSeconds=15`）；`lan_sync_control` 增加 `action="probe_lan_discovery"` 触发一次局域网 UDP 探测并返回结果。开发版与正式 NativeAOT 使用同一工具与 Schema。

## 曲库集合与 Windows 文件副本（P3）

新增 `sync_collections`、`sync_control`、`sync_status`、`sync_conflicts`、`sync_backups`，完整工具集为 **50 个**。与设置页共用正式服务，详见[副本行为与恢复边界](../../docs/windows-replicas.md)。

- `sync_collections`：list 仅 action；create 必填 folderId/name，主 PC 才能创建；bind 必填 collectionId/folderId，新映射保持暂停；unbind 必填 mappingId，要求已暂停且事务已确认。拒绝无关字段。
- `sync_control`：必填 action/mappingId；start/resume 启用指定映射，sync 执行一轮，pause/cancel 中断该映射并保留检查点。不会默认控制全部连接。
- `sync_status`：可选 mappingId；最多 8 个保留映射，返回作用域、阶段、游标、退避、未确认事务与冲突数，不输出凭证或原生目录身份。
- `sync_conflicts`：必填 action/mappingId；list 可选 offset，最多 100 行；choose 必填 id/replicaId/version，version=null 表示该副本已删除。捕获的双方版本再次校验后才执行。
- `sync_backups`：必填 action/mappingId；list 可选 offset；restore/purge 必填 receipt，禁止 offset。写操作要求暂停；恢复拒绝再次编辑的现文件，清理要求事务已确认。

## 个人数据同步组（P2）

P2 新增 `sync_peers`、`sync_groups`，与设置页共用正式业务服务；计入上述 P3 工具后完整工具集为 50 个。LAN 能力增加 `syncGroupProtocol=1`、`userDataFormat=3`，TLS v4／文件协议 3 保持独立。

`sync_peers`：list 无其他参数；pair 必填 invitation；forget 必填 peerId，拒绝活动组上游。最多 32 个脱敏连接，邀请属于敏感输入。

`sync_groups`：status/create/sync/pause/resume/recover/compact 仅接受 action；join 必填 peerId；remove/allow_recovery 必填 actorId。无关字段拒绝。状态包括 generation、durable cursor、pendingUploads、成员确认、clockAheadMs 和安全错误。加入保留旧编辑时间并停用 format 2／目录交换。compact 等待所有有效成员确认，不删除墓碑。恢复需主 PC 先 allow_recovery，只重提未确认修改并保留原 HLC。

个人数据无需文件映射即可同步。P2 当时未注册集合／文件控制工具；这些能力现已由上方 P3 接入。详情及验证脚本见[个人数据组说明](../../docs/personal-data-groups.md)。以下 P0／P1 小节保留各阶段历史边界。

## 多设备同步准备（P0）

P0 阶段只增加了[多设备共享合同基础](../../docs/sync-group-contract.md)和跨 Windows／Android 回归测试，当时没有接入客户端服务或发布新的 LAN capabilities，也没有注册组和集合占位工具。当前 P2/P3 已交付的接口见上文；实现仍按[实施计划](../../docs/multi-device-sync-plan.md#7-界面与-windows-mcp)同步维护运行时描述、严格 Schema、文档及真实客户端验证。

## 手机多 PC 连接（P1）

`lan_sync_status.peerScheduleProtocol=1`，LAN capabilities 同名字段为 1。手机的认证调度上报可增加 peerId（手机本地连接 ID，不是凭证）、pairedComputerCount（整数 1–32）、metadataPeer（布尔）。字段仍在 `fileSync.schedules[].schedule` 中按原 scope 查询，reportedAt 表示上报时间；不提供对其他 PC 的授权或控制。一个手机可保留多台 PC 的独立映射、取消与退避，当前查看的电脑不改变传输路由。该轮次 last* 文件计数仍是手机轮次聚合，不能据此视为每台 PC 的独立传输统计。

既有 `lan_sync_status` 无参数，工具集和输入 Schema 保持兼容；只读诊断及描述更新共用于日常／正式版。手机连接旧 PC 时不发送未协商的额外字段。详情及真实客户端证据见[多 PC 独立连接](../../docs/multi-peer-connections.md)。本阶段没有发布 syncGroupProtocol、userDataFormat=3 或组管理占位工具。

## 外网扫码地址

`lan_sync_control action=external_address`、必填 `externalAddress`，保存独立于监听地址的手机连接端点。例如 `{"action":"external_address","externalAddress":"music.example.com:45678"}`。接受 `域名:端口`、`tls://域名:端口`、`https://域名:端口`（https 省略端口时为 443），统一保存为 `tls://host:port`；空字符串清除。拒绝路径、账号、查询参数、IPv6、回环、未指定及广播/组播地址。保存不依赖 DNS 在线，不改监听、路由器或现有设备凭证，并使尚未使用的邀请码失效。

`invite` 省略 `host` 时使用已保存外网主机和外网端口；`includeQr=true` 使用同一端点且校验 DNS。旧 `host` / `advertisedPort` 调用保持兼容，显式 host 优先；无 host 时禁止单独覆盖 advertisedPort。桌面设置页保存外网地址后，生成的邀请及二维码均使用该地址；未保存的编辑会阻止生成，防止扫到旧地址。二维码仍是现有 `jeeklan://host:port/fingerprint/invitation` 格式，Android 无需协议改动。地址重启后保留。

路由器需配置 **TCP 透传**，把外网端口映射到本机 IPv4 和实际监听端口。`https://` 仅是端点输入形式，服务不是网站，不支持 HTTP 反向代理及 URL 路径。新状态字段 `externalAddress`、`externalTransport=tls-tcp`、`externalReachability=not_verified` 不表示公网连通测试通过；Windows 入站规则也不能证明路由器/运营商可达。开发版与 NativeAOT 使用同一工具、Schema 和服务。

## 关联打开与临时目录

`open_files` 接受 `paths`（1–1000 个现存的绝对音频文件路径，不接受目录），复用文件关联和命令行打开的同一服务。先提交播放请求，再在后台读取第一个成功打开文件的所在目录，在“文件夹”导航下显示标为“临时”的目录项及同目录支持的音频文件。只读直接子文件，不递归、不注册曲库、不启动目录同步，临时项在退出后消失。多个文件仍按传入顺序播放；从临时列表点播歌曲后，列表才成为播放队列来源，沿用排序、筛选和连续播放。原队列手工插入项沿用播放器规则。

```json
{"paths":["D:\\Music\\Album\\song.flac"]}
```

工具返回 queued 仅表示已接受，且不激活窗口；需要显示时单独调用 `show_window`。`get_diagnostics.externalFiles` 返回 `state`（idle/opening/loading/ready/failed）、`directory`、`trackCount`、`failedFiles`、`generation`、`policy="play-before-directory-read"`、`recursive=false`、`persisted=false`。`song_filter` 的 status 可分页读取完整临时列表，`get_track` / `play_tracks` / `edit_queue` 可使用其会话内 trackId，`get_status` 读实际播放状态。`loading` 时列表可能先显示显式打开的歌曲；目录读取失败保留播放和初始列表。连续打开以后一次为准；后台结果不会抢走用户已切换的浏览页面。临时来源编码为 `temporary-folder`，不在下次启动恢复；开发版和正式版提供同一工具、严格 Schema 和行为。工具目录现为 43 个。

`ExternalFileOpenTests` 验证播放先于目录枚举、空曲库、同目录点播、不递归、不入库、多文件顺序、迟到结果、连续打开及 MCP 错误输入。真实客户端另以外部进程参数转发和实际列表双击、截图验收；Headless 验证不能代替该步骤。

`python desktop/tools/test-external-open.py --exe bin/JeekMusic.exe --report desktop/artifacts/<new-name> --ui` 使用独立数据目录、120 秒静音 WAV、播放器静音和关闭自动设备格式写入，验证真实启动参数、单实例转发、生产 MCP、同目录歌曲右键播放、切换浏览后 Ctrl+L 定位返回及重启后清除临时目录；通过 Windows UI Automation 和窗口输入操作实际客户端，并保存截图和 JSON 报告，不改用户曲库。该验证仍会打开共享音频输出。

## 启动、退出耗时诊断

`get_diagnostics` 无参数，兼容增加 `lifecycle`：`units="milliseconds"`，
`startup.servicesReady/windowOpened/libraryReady` 是从进程创建到对应阶段的累计毫秒数；
`shutdown` 是本进程已完成退出阶段的单独耗时。退出后通过日志读取
`[lifecycle] shutdown.preferences/player/library/firewallWait/total`，也可以用
`get_logs` 在下次启动后查看上次退出记录。时间诊断不包含歌曲名、凭据或音频数据。

局域网自动恢复异步执行，`lan_sync_status.starting=true` 且 `enabled=false/port=0`
表示正在检查防火墙，主窗口、MCP 和本地播放可以继续使用。只有精确规则验证成功才开始监听。
`lan_sync_control action="start"` 仍在监听就绪或失败后返回；等待期间不占用 UI 线程或服务锁。
`action="stop"` 可取消尚未完成的启动，旧结果不会重新打开服务；配置监听地址前仍须先停止服务。
`firewall.durationMs` 是最后一次防火墙检查/清理的耗时。现有工具和参数 Schema 保持兼容，
开发版、正式 NativeAOT 版使用同一实现。正常退出关闭监听并等待所属规则清理验证，不跳过保存。

`lifecycle.shutdownState` 为 running/requested/cleaning；日志中的 `shutdown.uiHidden`
是退出请求到主窗口隐藏的毫秒数，独立于完整清理耗时。托盘菜单点击先返回，随后关闭窗口并
异步等待规则清理，不在菜单回调中同步等待 PowerShell。辅助进程通过私有 stdio 复用固定嵌入脚本，
避免每次退出重启 PowerShell/重新加载 NetSecurity；进程在无操作时等待 stdin，保留模块内存。
`firewall.helper` 返回 reuse、processId（关闭后为 0）、starts 和 requests。
辅助进程权限与客户端原有权限一致，不缓存额外的管理员授权；需要 UAC 时仍调用原有的单次固定助手。
正常退出验证清理后关闭助手，父进程退出导致 stdin EOF 也会关闭助手。没有新增网络端点或命令执行工具。

启动优化兼容增加 `lifecycle.startup.mainEntered/platformStarting/themeReady/rowsReady` 等累计毫秒数，
以及 `startupWork`（主题、设置、数据库、设备偏好、主窗口构造/恢复、托盘等阶段的单独耗时）。
`compositeImagePresent` 仅表示运行目录存在 `JeekMusic.r2r.dll`，不代表清空了 Windows 文件缓存。
日常版使用 Release 依赖系统 .NET 的普通 IL 版本（不启用 ReadyToRun，`compositeImagePresent` 为 false），正式发布使用 NativeAOT，两者使用相同的启动逻辑和 MCP。
日常托管版依赖系统 .NET 10 x64，不附带运行时。`get_diagnostics.dotnetRuntime` 返回
`kind`（framework-dependent/self-contained/native-aot）、实际 CLR `directory`（NativeAOT 为 null）
和 `version`；原有 `runtimeDirectory` 继续表示应用依赖目录，保持兼容。
例如 `runtimeDirectory` 为包内 `runtime/` 时，`dotnetRuntime.directory` 可指向系统
`dotnet/shared/Microsoft.NETCore.App/10.0.x/`。应用必需的 `System.Numerics.Tensors.dll`
是独立 NuGet 依赖，保留在应用目录，不属于附带的共享框架。
窗口出现前只恢复输出设备偏好，不访问音频硬件；首次播放前不创建 libmpv 或预加载暂停歌曲。
队列/顺序/手动标志、当前歌曲和位置仍恢复，`engineReady=false`、`idle=true`、`outputState=idle`
在首次播放前为正常状态；暂停状态跳转保留位置，首次播放仍先验证设备和音量安全。
音量只读监测在窗口显示后启动；`volumeState.endpointReadPending=true` 时显示“正在读取设备音量”，
滑块暂不可调，不把尚未读取当作失败。输入参数 Schema 和工具集合不变，不安装常驻预启动程序。

真实客户端测量脚本（Windows PowerShell 5.1/7）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File desktop/tools/test-lifecycle.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File desktop/tools/test-lifecycle.ps1 -ExitViaTray -Runs 1
```

脚本使用独立数据目录、无配对设备的临时端口、真实后台窗口和 PrintWindow 截图，
通过 WM_CLOSE 测量正常退出，证据写入 `desktop/artifacts/lifecycle/`。
复制日常曲库和队列用于恢复验证，关闭在线获取、自动分析和歌词/封面嵌入；不修改日常设置。

## 双端文件同步冲突

`lan_file_conflicts` 与 PC 主界面提示和冲突窗口共用服务：`action="list"`
按 `offset` 分页（每页 100 条），返回 `total/rows/hasMore/next`；
两端 `local/remote` 各含 `sizeComparison`（`larger/smaller/equal/unavailable`）与
`modifiedComparison`（`newer/older/equal/unavailable`），均相对另一端，以原始整数精确比较；
任一端不存在则为 `unavailable`，不把删除当成零大小或最旧版本。
`action="open"` 打开同一个比较窗口；`action="choose"` 指定记录的 `id`
和 `choice="local"`（手机）或 `"remote"`（电脑）。记录包含两端的存在／删除状态、
字节大小、纳秒修改时间、相对路径、设备和已确认选择。ID 绑定双方版本及基线，
不接受过期版本或相反的第二次选择。choose 只持久化意图，不代表已执行；手机下次
同步重新校验后才传输或删除，完成确认后双方移除提示。离线手机需重连才能执行。

LAN capabilities 新增 `conflictProtocol=1`；协议 2 增加 `file_conflict`、
`file_conflict_choose`、`file_conflict_clear`，全部沿用设备认证和 mapping scope
隔离。冲突选择会改变 `file_revision` 的提示版本，以触发现有自动同步轮次。
`lan_sync_status.fileSync` 增加 `pendingConflicts/conflictProtocol`。
开发版和 NativeAOT 均提供 41 个工具。list/choose 不读取音频内容或计算文件哈希。

冲突刷新：PC 窗口订阅服务变化，`list` 不再发出无变化通知，避免刷新回环。
`lan_sync_status.fileSync` 和 LAN capabilities 新增 `conflictStatusProtocol=1`。
认证后的 `file_conflict_status(scope, ids)` 每次最多查询 100 个不可变 ID，返回
`rows/missing/revision`，沿用 scope 所属设备校验、请求速率及单文件工作预算。
只读查询不重新登记已清除的记录；`missing` 仅触发重新核对，不授权手机清除冲突。
手机前台每 2 秒轮询一页当前冲突，选择后立即尝试独立连接提交，不中断传输。
并发操作繁忙或离线时保留意图重试；旧 PC 不支持该能力时保留原同步路径。
文件确认后逐条发布冲突列表和首页计数，并刷新对应歌曲，不等待全映射结束。
MCP 工具及参数 Schema 无新增或不兼容变更；描述与两种运行时同步更新。

Windows 客户端内置 MCP 服务，Debug、Release 和 Native AOT 发布包使用相同的工具、参数校验和业务服务，没有开发专用开关。播放器的窗口、托盘和 MCP 操作共享同一份播放状态、队列和曲库。

## 标注状态和当前列表

`search_tracks` 新增可选 `annotation: "all" | "manual" | "unannotated"`，默认 all。manual 为 MOOD/VOICE/GENRE/CALMNESS 任一当前有效 MANUAL 值，包括与自动同值；unannotated 为严格补集，包含未分析和只有 AUTO/PERSONAL 结果的歌曲。不查询审计、学习或封存答案。与 query/folderId/artistKey/albumKey/tags 作 AND，在排序和分页前筛选整个结果；不保存 UI 设置。兼容 `onlyManual=true`（manual）和 false（无额外限制）；true 与显式 all/unannotated 冲突报错，不制造永远为空的组合。

新增 `song_filter`：`action="status"` 仅读当前 UI 筛选和列表，另可 offset/limit；`action="set"` 至少提供 annotation 或 tags，省略字段保持当前值，`tags=[]` 清除标签及演唱语种限制，`annotation="all"` 清除标注状态限制。tags 每维最多一个；经同一 UI 服务本地保存、刷新目录/艺人数及完整列表，不修改标注或直接播放。返回 annotation/tags/source、ready、rowCount（包括缺失引用）及 total/items/nextOffset（有 Track 的完整当前列表分页）。ready=false 表示正在计算，items/total 暂为空；继续 status 读刷新后的结果。沿用搜索页在筛选后最多展示 200 首的既有行为。

`get_diagnostics.songFilter` 只读报告 annotation/tagFilter/ready/rowCount、policy=`current-effective-MANUAL-any-four-dimensions-complement`、learningAnswersIncluded=false，不创建窗口。`fetch_resources` status 的 currentList 兼容增加 annotation。两者均使用同一筛选偏好；开发版与 NativeAOT 工具目录、Schema 和实现相同。checkpoint_client 保全当前实时状态，重启后仍保留标注筛选。

```json
{"annotation":"unannotated","tags":["VOCAL"],"offset":200,"limit":50}
```

上例用于 search_tracks，查询完整曲库中尚无有效手工覆盖且为人声的歌曲的第二百首之后。`python desktop/tools/test-unannotated-mcp.py --exe <path> --data desktop/artifacts/<new-name>-fixture --report <report.json>` 使用 245 首生成静音夹具和独立数据库，覆盖四维、同值、AUTO 撤回、历史、组合、分页、选择连续性、兼容参数及持久化，不触碰用户库。

## 主列表标签列与纠正诊断

四维独立可选列与单元格/右键快捷纠正见[使用说明](../../docs/smart-tag-columns.md)。单元格只针对点击歌曲的单维度，右键直接显示四行并排操作按钮，支持捕获的批量目标；两者与完整面板共用现有 `set_smart_tags` 对应服务，不新增重复工具。具体值即使等于自动也写手工覆盖，恢复自动仍写带时戳的 null 同步记录，审核不作独立真值。提交后立即刷新快照与筛选。

只读 `get_diagnostics.mainLayout.smartTagColumns` 返回 `columns[]` 的 `tag`（Mood/Voice/Genre/Calmness）、`dimension`（MOOD/VOICE/GENRE/CALMNESS）、`visible`、实际 DIP `width` 和 `order`；`missingValue="—"`、`sourceDisplay="cell-tooltip-and-menu"`、`manualCheckPolicy="manual-overrides-only"`、`cellAction="single-track-dimension-menu"`、`cellKeyboard="Enter/Space"`、`batchAction="inline-four-row-panel"` 说明 UI 语义。`quickCorrection` 包含 `state`（idle/saving/saved/failed）、`dimension`、`targetCount`、`busy`，只报最近快捷操作，不含歌曲名称。主窗尚未创建或关闭时沿用 `mainLayout.created=false`；读取不创建窗口、改布局或读取剪贴板。来源详情继续使用 `get_track.tagSources` / `explain_analysis.sources`；不新增参数，原严格对象 Schema 保持一致。

四列 MANUAL 有效值旁的矢量铅笔（同值手工覆盖也显示；AUTO/未识别不显示）继续由现有来源驱动。诊断兼容增加 `manualIndicator="vector-pencil-after-label"`、`manualIndicatorPolicy="effective-value-with-MANUAL-source"` 和 `realizedCells[]` 的 `trackId/dimension/manualIndicatorVisible/helpText`，读取实际已实现单元格，不创建/滚动虚拟化行。中英文来源为“手工标注 / Manually annotated”。

`selectionAfterCorrection` 返回 `policy`（first-target-in-original-list-next-survivor-then-previous-then-anchor）、`result`、`pending`、`selectedTrackIds`、`selectedFullyVisible`、`rowsGeneration`、`computingRows`。保存成功等待新列表后，按修改前实际列表中的第一首目标找下一首仍可见歌曲，尾部回退上一首/原锚点，空列表无选择；不改变播放队列/当前播放/进度。有主窗时 `set_smart_tags` 与四列/右键/完整面板共用该逻辑；无主窗不创建窗口。迟到刷新不会抢走用户主动换选或搜索/来源切换后的选择；保持打开的右键面板复用原目标与锚点，连续改维度不会逐首推进。失败不推进。普通快照/同步刷新保全当前选择与视口。以上均无新增工具或参数，原 Schema、sourceDisplay 及来源读取保持兼容，Debug/Release/NativeAOT 同一实现。

## 连接

向支持 MCP stdio 的软件添加以下配置，把 `command` 改为本机的实际程序路径：

```json
{
  "mcpServers": {
    "jeekmusic": {
      "command": "D:\\MyOpenSource\\JeekMusic\\bin\\JeekMusic.exe",
      "args": ["--mcp"]
    }
  }
}
```

发布包使用解压后的 `JeekMusic.exe` 路径；保留其旁边的 DLL、模型等完整文件。接口不需要 Python、Node.js、管理员权限或额外安装服务。

日常入口为 `bin/JeekMusic.exe`，通过根目录 `build-and-run.cmd` 构建 Windows x64 自包含绿色包，无需系统 .NET。根目录保留入口，运行依赖在 `runtime/`，模型/组件/许可证在各自子目录；默认数据在 `bin/data/`，`JEEKMUSIC_DATA` 优先。普通 build/test 和 publish 不覆盖日常目录。整包复制时保留 `portable.json` 及全部子目录。旧 output 归档和数据迁移规则见 [开发说明](../README.md#开发与验证)。

只读 `get_diagnostics` 兼容增加 `runtimeDirectory`、`modelsDirectory`、`preferencesDirectory`、`portable` 和 `dataDirectorySource`（portable/environment/localAppData）。`appDirectory` 始终指向包根目录，`processPath` 指向启动入口；`dataDirectory` 和 `logsDirectory` 报告实际路径。输入仍为无参数严格对象，无新增工具或开发开关。开发和 NativeAOT 使用相同描述与 Schema。

`--mcp` 启动轻量 stdio 转发进程，通过命名管道连接当前 Windows 用户的播放器。播放器没有启动时，会自动以 `--tray --background` 启动；默认不激活窗口。曲库及上次队列恢复后接受连接，连接超时为 30 秒。多个软件可同时连接，命令在播放器 UI 线程串行执行。关闭 MCP 的 stdin 会结束转发进程。若希望断开后持续播放，建议先正常启动播放器：部分 MCP 宿主在结束连接时会终止它启动的整个进程树，包括自动启动的播放器。

管道按 Windows 用户和数据目录隔离，限制为当前用户，不监听 TCP 端口。同一用户启动的 MCP 客户端能够读取曲库路径、日志并修改播放器数据。使用独立数据目录测试时，在配置中增加环境变量，且所有需要连接这个实例的软件使用相同目录：

```json
"env": {
  "JEEKMUSIC_DATA": "D:\\Temp\\JeekMusicMcpTest"
}
```

## 工具

### 桌面版更新检查

`check_update` 接受空对象 `{}`。它通过与“设置 → 关于 → 检查更新”相同的服务（基于公共库 `JeekTools.Update`）并行查询 CNB 与 GitHub 固定 `latest` 发行版中的 `desktop-latest.json` 清单，并独立并行同步本机缓存的最新手机端 APK（即使 PC 端自身没有更新或桌面端清单检查失败，也不会阻断手机端安装包同步）。返回 `currentVersion`（开发版含构建时间）、`currentVersionNumber`、`buildTime`、`releasesPage`、`mirrorReleasesPage`、`preferredSource`、`available`、`desktopError`、`update` 以及 `companionPackage`（本机缓存手机端 APK 的版本、大小、SHA-256 及是否刚触发下载）。`get_diagnostics` 同步提供 `displayVersion` 与 `buildTime` 字段。

### 手机端扫码下载（PC 本机服务）

`get_mobile_download` 接受可选参数 `{"sync": true|false, "probe": true|false}`，复用桌面端“下载手机端”弹窗对应的 PC 本机下载服务（默认随 PC 端开启的局域网服务端口提供 `/download` 与 `/d/{token}` 页面及 APK 下载）。`sync=true`（或未传参数且本机尚未缓存 APK）时会自动向 CNB/GitHub 同步最新 `JeekMusic-android.apk` 到本机；`sync=false`（或 `probe=false`）时仅返回当前本机服务状态和缓存安装包信息而不访问外网。返回 `mode`（`"pc_server"`）、`serverEnabled`、`port`、`isLoopbackOnly`、`downloadUrl`、`lanUrls`、`externalUrl`、`externalExpiresAt`、`version`、`versionNumber`、`size`、`sha256`、`localPackage` 和 `qrPngBase64`（本机下载页二维码 PNG）。`lan_sync_status` 同步返回 `appUpdateProtocol=1`、`appPackage`、`lanFirstProtocol=1`、`lanEndpoints` 与 `externalEndpoint` 诊断信息（与 `pair`/`capabilities` 通告的局域网优先双地址列表一致）。

### 歌名复制快捷键诊断

歌曲列表 Ctrl+C 将选中行的完整显示歌名写入系统剪贴板，多选按当前列表顺序以换行分隔，包含虚拟化行，保留重复条目；不可用播放列表行沿用界面显示名称。无选择不修改剪贴板，输入框保留原生文字复制。

`get_diagnostics.mainLayout.songCopy` 提供 `shortcut`、`order`（current-list）、`selectedCount`、`state`（idle/copying/copied/failed）和 `lastCopiedCount`（最近成功复制数量，初始为 0）。该诊断不读写系统剪贴板、不返回其内容、不创建窗口；窗口尚未创建时沿用 `mainLayout.created=false`。工具输入 Schema 和数量不变，开发版与 NativeAOT 共用代码。MCP 获取歌名仍使用 `get_track.title` / `search_tracks.items[].title`；不新增任意剪贴板读写能力。

### 当前列表全部封面 / 歌词

`fetch_resources` 与歌曲列表标题栏“更多 → 获取全部封面 / 获取全部歌词”、右键选中项获取、设置页全库获取共用同一个批量任务入口和 `OnlineFeature.Fetch`。Debug、Release、NativeAOT 完整共用，无额外开关；工具总数为 26，其余工具参数保持兼容。该工具可能联网和按保存选项写入音频，标记 `openWorldHint` / `destructiveHint` 为 true；status 是同一工具内的只读操作。

```json
{"action":"start","kind":"covers","scope":"current_list"}
{"action":"start","kind":"lyrics","scope":"track_ids","trackIds":[12,34]}
{"action":"status"}
{"action":"cancel"}
```

`current_list` 捕获当前来源、子文件夹选项、智能标签筛选与搜索结果的完整 Rows 集合，包含未滚动呈现的虚拟化行；不取选中项，不扩成全库。搜索保留现有“只显示前 200 首”语义。正在重算的列表和没有可获取歌曲的列表返回业务错误，菜单相应禁用；无法匹配本机歌曲的播放列表条目不加入任务。播放列表重复条目保留在目标计数，实际获取按歌曲去重，封面按专辑（无专辑时按歌曲）去重。UI 在确认之前、MCP 在立即返回之前固定目标快照，之后导航/筛选不改变任务范围。

“全部”只扩大歌曲目标，不强制重新下载或覆盖资源。已有本地封面不联网；按现有保存策略可为同专辑缺少独立封面的文件补齐同名图/内嵌封面，这可能涉及当前列表之外的同专辑成员，沿用原行为。已有同名 `.lrc` 歌词文件时直接使用、不联网；当歌词保存位置为“写入音乐文件”时，对非 CUE 歌曲直接将该 `.lrc` 文件内容嵌入音频文件，写入成功后删除该 `.lrc` 文件（播放中占用则延后到切歌或空闲后嵌入并删除，写入失败或不支持格式则保留 `.lrc` 文件且不复制到隐藏目录或缓存）。其他已有本地/缓存歌词（隐藏目录、应用内缓存、内嵌歌词）仍跳过；保存位置变更的后台迁移仍是独立流程。手动任务仍沿用缺失重试规则：封面重试此前未命中项，歌词保留既有未命中冷却。MCP 要求该类在线功能已启用，未启用时报错，不弹窗、不启用功能、不改保存配置。UI 保留已有启用和批量写入确认。

所有 UI/MCP 批量入口共用单任务保护（包括等待 UI 确认），忙时新任务返回错误；菜单禁用并提供“取消批量获取”。后台顺序处理并定期让出 UI，取消为协作式，不回滚已完成写入；当前不可中断写入结束前仍忙。`status` / `get_diagnostics.resourceBatch` 返回 `state`（idle/preparing/running/cancelling/completed/cancelled/failed）、`busy`、捕获的 `scope` / `source` / `targetSongCount`、去重后的 `totalUnits` / `processedUnits` / `savedUnits` / `failedUnits`、`unit`（album-or-track 或 track）、`currentTitle` 与 `rangePolicy`。总数为 0 的 preparing 表示后台正在准备去重集合；processed 仅计已完成项，saved 是保存单位数。无匹配或已有资源跳过不是失败。状态保留至下一次任务；UI 选中项/设置页全库任务的 scope 分别为 selected/library。`currentList` 另报当前浏览列表的 ready/title/source/availableSongCount/tagFilter/rowsGeneration，便于区分浏览范围和已发起任务范围。get_diagnostics 无新增参数。

`python desktop/tools/test-resource-batch-mcp.py --exe <JeekMusic.exe>` 使用临时数据目录、离线虚拟歌曲、预置缓存以及隔离本地 FLAC/LRC，验证真实 stdio/命名管道、重复歌曲去重、缓存歌词跳过、同名 `.lrc` 在嵌入模式下自动嵌入并删除原 `.lrc`（且再次获取不再重写）、空列表/无效范围/在线关闭/Schema 错误、状态及完成后取消、保存设置/队列未改变。没有网络来源，不播放、不写用户媒体。`ResourceBatchTests` 用真实 Headless 菜单/DataGrid、虚拟化、fake 设备与隔离媒体补充验证全量/选中、筛选/来源、任务快照、重入/取消、专辑去重、封面三种保存策略以及同名 `.lrc` 在非嵌入/嵌入/播放占用/CUE/不支持格式/合并写入下的行为；这些不能替代真实客户端 UI 验收。

### 远程音频端点与设备 ID

`get_output.devices[].id` / `volumeState.actualDeviceId` 中完整的 Windows 端点 ID 按不透明字符串原样使用，包含远程桌面重定向的 `Remote Audio`。`set_output.device` 使用列表返回的准确 ID 或 `auto`，不要自行补本地设备前缀；音量读取、共享格式查询/恢复和独占协商共用同一个转换入口，仅保留旧版 mpv 的裸花括号 GUID 别名兼容。`volumeState.diagnostic` 的端点解析错误包含实际尝试的 ID 和 HRESULT，便于区分设备真正失效与解析错误。输出工具字段类型/校验保持兼容，仅补充描述和 device 参数 Schema 的说明；开发与正式版本使用相同代码。

远程端点仍按实际能力处理，不按名称禁用输出。`supportedFormats` / `exclusiveRates` 为空表示没有探测到驱动接受的独占完整组合，不代表当前共享混音不可用。共享自动匹配无法选格式或格式写入失败时，沿用已有策略保留实际 Windows 格式并报告原因，不覆盖 `automaticFormat` 永久偏好；播放格式/转换由真实读回报告。此修复不新增独占转共享或失效固定设备转默认设备的静默回退，端点/音量真实读取失败仍暂停，`auto` 继续跟随系统多媒体默认端点。暂停输出空闲语义及临时格式恢复行为保持不变。

只读实机回归：设置 `JEEKMUSIC_TEST_ENDPOINT_READ=1` 后运行 `AudioEndpointIdTests.RealDefaultEndpointRoundTripsThroughVolumeAndFormatReadersWithoutMutation`，验证默认端点、原始完整 ID、`wasapi/` ID 的音量与格式一致、独占查询一致，以及失效 ID 不回落其他设备；不写音量/格式，也不启动音频流。其余回归覆盖完整远程/本地 ID、旧 GUID 别名、受限格式共享播放、设备失效重试和暂停续播。实际远程播放另由生产 MCP 的 `playback`、`get_status`、`get_output`、`get_logs` 验证；进度推进不能证明远端听到了声音。

实际名称、描述、JSON Schema 和只读/破坏性提示由 `tools/list` 提供。所有工具接受对象参数，拒绝未知参数和类型、枚举、范围错误。列表的默认页大小为 50，最大为 200；使用 `offset`、`limit` 分页，返回 `total`、`items`、`nextOffset`。队列和播放列表的位置均从 **0** 开始；歌曲、文件夹和播放列表的数字 ID 仅在当前数据目录内有效，歌曲另有稳定的 `trackKey`。

`get_diagnostics.tagWriting` 返回生产标签写入策略版本、新MP3/已有v2.3版本策略、文件大小上限、最近检测到的原生格式及 `saved` / `rejected` 结果和原因；不返回歌词内容。`get_logs(kind="app")` 的 `[tagwriter]` 记录同一写入服务的成功、保全验证及拒绝原因。封面/歌词仍通过既有在线/离线保存业务调用写入器；不新增绕过播放避让、验证或回退的直接文件写入工具。既有接口参数 Schema 保持兼容，Debug/Release/NativeAOT一致。格式、保留字段、复杂输入拒绝和外部保存回退见[跨端写入契约](../../docs/tag-writing-policy.md)。

策略3的 `transaction=journaled-guarded-source-and-validated-candidate` 同时绑定源文件与已验证候选的身份/哈希，并验证 ADS、完整可读安全描述符和文件属性。改名前把原路径、候选/保留原件位置、预期身份/哈希及属性摘要持久化到数据目录 `tag-transactions/*.json`。启动曲库前和每次扫描枚举前自动恢复；已有 `rescan_library` 可重试同一恢复服务，无需重启或新增文件路径参数。`recoveryPending`/`recoveryProblem` 是只读诊断，`get_logs` 记录映射与失败原因。恢复冲突不覆盖，受影响目录暂缓扫描，不删除缺失记录。源路径仍可短暂缺失，不能称为持续可见的原子替换；过程强杀恢复已测试，不冒称断电持久性。特殊属性、未知备份记录或权限无法保全则明确 `rejected` 并走外部保存。MP4位置布局及ID3失效帧仍拒绝。既有参数 Schema 保持兼容，开发/NativeAOT一致。

| 工具 | 参数与行为 |
|---|---|
| `fetch_resources` | `action`：`start` / `status` / `cancel`。start 必须给 `kind`（`covers` / `lyrics`）及 `scope`（`current_list` / `track_ids`）；track_ids 另需 1–1000 项 `trackIds`，current_list 拒绝该字段。status/cancel 只接受 action。详见下节；会按既有保存设置获取缺失资源，可能嵌入音频 |
| `get_status` | 无参数。当前歌曲、播放/暂停、秒数、音量、随机/循环、队列位置、曲库数量、扫描状态和快照版本 |
| `search_tracks` | `query` 可省略或留空浏览全库；沿用 UI 搜索和排序服务，可按 `folderId`、`artistKey`、`albumKey` 同时筛选；默认使用已保存排序，无偏好时文件修改时间倒序。可选 `sort`（`FileName` / `Modified` / `Title` / `Artist` / `Album` / `Duration` / `Format`）、`reverse` 仅覆盖本次查询，不保存设置；先排序再分页。结果包含 `artistKeys`、`albumKey` 和下述修改时间字段 |
| `edit_file_tags` | 修改一首曲库歌曲的内嵌标签，保留文件修改时间并刷新曲库。必填 `trackId`，另传至少一个字段。格式及清空规则见下文。 |
| `get_track` | `trackId`。详细元数据、音频文件路径、稳定键、已提交的智能标签和缓存修改时间，包括 CUE 分轨；原 `tags` 保持兼容，新增 `tagSources`（各维度 `AUTO` / `MANUAL`，无结果为 null） |
| `explain_analysis` | 必需 `trackId`，可选 `includeReviews`。只读 automatic/final/sources、标题强制古典来源、分析/规则版本、完整性/待重排、片段位置/有效窗/得分/错误、阈值距离（非概率）、追加原因/预算。可返回最多最近 100 条本地审核快照；不启动音频分析或改变状态 |
| `set_smart_tags` | `trackIds`（1–1000 项）和至少一个 `mood` / `voice` / `genre` / `calmness`，可选 `reason`（<=500 字）。事务内追加纠正前后审核记录，不自动当独立真值。运动为 `SPORT` / `NON_SPORT`，人声为 `VOCAL` / `INSTRUMENTAL`，曲风为 `CLASSICAL` / `NON_CLASSICAL`，独立平静程度为 `CALM`（安静） / `NON_CALM`（非安静）；每类也可用 `AUTO` 恢复自动。省略的维度及其同步时间戳保持不变。支持曲库中的离线歌曲，不要求文件在线；先验证全部歌曲和输入，再一次事务写入覆盖及重算结果，失败全部回滚。等待提交和同步通知后返回去重歌曲的 `count`、`items`（包含 `tags` 和 `tagSources`），不播放、分析音频或修改文件元数据 |
| `play_tracks` | `trackIds` 数组（1–1000 项）、可选 `startIndex`（默认 0）、`shuffle`。先校验全部歌曲可用，再按指定列表播放；与界面一样保留待播的手动队列 |
| `playback` | `action`：`resume` / `pause` / `toggle` / `next` / `previous` / `seek`；`seek` 另需 `seconds`，相对于当前分轨起点（绝对位置，不是增量）；需已加载可 seek 的歌曲，或显式暂停释放后保留的歌曲（只改保存位置，不开启音频），否则返回业务错误。显式 pause/toggle 暂停先关闭流并恢复本客户端临时格式，保留歌曲/队列/位置；resume 先重新匹配共享自动格式，再从原位播放，内部切歌/重建暂停不恢复。保留播放/暂停；终点限制在曲尾前 1s（不足 1s 的歌曲为 0），避免直接 seek 到 EOF；超出时长仍返回参数错误。`next` / `previous` 成功选曲或回到开头后直接播放，包括原先暂停的情况；上一首仍遵循超过 3 秒先回到当前分轨开头的规则。空队列无操作；加载或 seek 失败不会恢复旧曲播放。切歌仍受输出安全门控约束，不会代替物理音量确认 |
| `get_queue` | 支持分页，返回实际播放顺序、手动条目标记、当前位置，以及只读 `sourceState`（当前/待决来源、切源代次/状态、仅作历史的旧当前曲索引）；读取不提交待决切源 |
| `edit_queue` | `action`：`add` / `next` 另需 `trackIds`，`remove` / `jump` 另需 `index`，`move` 另需 `index` 与 `toIndex`，`clear` 清空。空队列添加歌曲会开始播放，与界面一致 |
| `set_play_mode` | 至少提供 `shuffle` 或 `repeat`（`off` / `all` / `one`） |
| `set_volume` | 至少提供 `volume`（0–100）或 `muted`。两种模式都设置当前实际设备端点主音量，共享下影响同设备其他程序；不持久化音量。`muted` 只静音播放器。不可调/写入失败返回业务错误 |
| `get_output` | 无参数。设备列表、共享/独占、音量安全、兼容的采样率摘要，以及完整 `audioFormat`（源、客户端流、真实端点、混音、精确组合能力与转换/失败原因） |
| `set_output` | 至少提供 `device`、`exclusive` 或 `automaticFormat`。`device` 来自设备列表，`auto` 跟随系统默认端点。`automaticFormat` 为共享自动匹配完整歌曲格式的布尔开关，false 不改动系统当前格式；独占始终自动协商，不另设格式选项。已在独占时修改共享开关需先切共享，或同时给 exclusive=false。设置持久化，重建保留 CUE 位置与播放/暂停意图 |
| `list_playlists` | 支持分页。播放列表 ID、UID、名称和时间戳 |
| `get_playlist` | `playlistId`，支持分页。按手动顺序返回条目，保留不可用条目 |
| `edit_playlist` | `action`：`create` 需 `name`；其余需 `playlistId`。`rename` 需 `name`，`delete` 删除列表，`add` 需 `trackIds`，`remove` 需 `positions`，`move` 需 `positions` 和 `target`（移动前的目标位置，可等于条目数）。触发正常持久化及同步事件，不删除音频文件 |
| `open_files` | `paths` 为 1–1000 个现存绝对音频路径；先播放，再异步显示第一个成功打开文件所在的临时目录。不注册曲库，返回仅表示排队；状态见 `get_diagnostics.externalFiles` |
| `folder_cover` | 按曲库根 ID 和相对子目录查询、指定或恢复文件夹封面，详见[文件夹封面](#文件夹封面) |
| `list_folders` | 无参数。曲库文件夹 ID、名称、完整路径和可用状态（不含临时目录） |
| `add_folder` | `path` 为存在的绝对目录；如果包含已添加的子目录，需显式提供 `replaceChildren: true` 才会替换。添加后排队扫描 |
| `remove_folder` | `folderId`。排队移出曲库，保留音频文件 |
| `rescan_library` | 可选 `full`，默认增量扫描；`true` 重建曲库 |
| `get_diagnostics` | 无参数（input Schema 仍为空对象，拒绝额外参数）。应用/协议版本、进程 ID、实际 EXE 路径 `processPath`、运行框架 `frameworkDescription`、架构 `processArchitecture`、是否支持动态代码 `dynamicCodeSupported`，以及原有数据/程序/日志目录、引擎状态、最近一次播放错误、状态、音频输出详情、`lyricsPanel` 跟随诊断、`artistList` 分组/可见位置诊断、`folderNavigation` 文件夹展开策略/收起偏好统计和 `mainLayout` 实际面板宽度/可见性/自动增宽状态 |
| `get_logs` | 可选 `kind`（`app` / `playback`）、`lines`（默认 50、最大 200）；读取日志尾部最多 64 KiB，不接受任意文件路径 |
| `show_window` | 无参数。显示并激活主窗口 |

`get_logs` 的 `kind: "app"` 可读取 `[tagwriter]` 成功或失败记录。成功记录包含文件路径、是否写封面 / 歌词及 `id3v1Preserved`，不记录歌词内容；它与客户端的真实嵌入流程共用日志，无新增参数或仅开发版开关。旧版本只记录失败，缺少旧成功记录不能证明未发生写入。

智能标签修正与歌曲右键一级「修正智能标签…」使用同一个事务服务。界面同时包含四个分类与演唱语言，各项显示当前值和来源并提供自动/可选值按钮（当前状态高亮，多选混合态初始均不高亮，无“保持不变”按钮）；只有应用才保存有变更的项，取消／Esc／关闭不保存。`set_smart_tags` 与 `singing_language` 不打开编辑器，也不需要额外确认。

```json
{"trackIds":[12,34],"voice":"INSTRUMENTAL","genre":"AUTO"}
```

上例把两首歌设为手动纯音乐、曲风恢复自动，运动维度及其同步时间戳不变。`tags` 结构兼容旧调用；`tagSources` 的三个小写键分别为 `AUTO`、`MANUAL` 或 null。`get_track` 和修正响应直接读取已提交结果；搜索／队列等批量结果沿用曲库快照，通常在 2 秒内刷新。

`python desktop/tools/test-smart-tags-mcp.py --exe <JeekMusic.exe>` 使用临时数据库、离线虚拟歌曲和缓存模型分数验证真实异步 MCP、单／批量修正、同值转手动、恢复自动清除记录、省略维度时间戳、无效输入及重算写入失败回滚，不播放音频。CI 对日常构建和 NativeAOT 发布包都执行它；原启动诊断脚本仍默认只读，无新增音频动作。

播放、seek 和音频输出由 libmpv 异步完成；返回的状态是命令执行后的即时快照，应再次调用 `get_status` 确认实际播放状态。扫描、添加/移除文件夹通过现有后台曲库队列执行，`queued: true` 只表示已入队。通过快照版本、扫描状态、搜索结果和日志确认结果；扫描失败原因也进入正常应用日志。

成功的工具调用同时返回 `structuredContent` 对象和对应 JSON 文本 `content`，便于程序及通用 MCP 客户端消费。工具参数/业务错误返回 `isError: true`；未知工具或 JSON-RPC 方法、协议格式错误返回 JSON-RPC 错误，不会因此终止正常会话。

### Windows 字体诊断

`get_diagnostics.typography` 提供只读字体信息：`defaultFamilyChain` 是配置的 `Microsoft YaHei, Segoe UI`，`initialized` 表示已有 Avalonia 应用。初始化后另有 `effectiveDefaultFamily`、`microsoftYaHeiAvailable`（系统是否安装准确的 Microsoft YaHei 家族）、`sample`、`normalFamilies` 和 `boldFamilies`。后两个数组从代表性中文实际排版后的 GlyphRun 读取家族，不是把请求字体名当成命中结果。未安装微软雅黑时正常使用后续字体及系统缺字回退，诊断如实报告。

查询不创建应用或窗口、不滚动、不播放。开发和正式版共用实现；当前工具目录见上节，`get_diagnostics` 仍无参数、空对象 Schema 并拒绝额外参数。

English: `typography` reports the configured/effective default chain, exact Microsoft YaHei availability, and the families actually used to shape the Chinese sample in regular and bold weights. Missing fonts use normal fallback. This read-only addition creates no window and adds no tool or argument.

### 空格播放/暂停与焦点

`playback {"action":"toggle"}` 与主窗口、迷你播放器的无修饰空格共用 `PlayerService.PlayPause()`：切换播放/暂停，保留曲目、队列及位置；暂停释放流并恢复本客户端拥有的临时端点格式，续播自动重新匹配并从保留位置继续。空队列仍为空操作，输出保护仍有效。沿用现有工具及参数，无新增键盘工具。

窗口内普通按钮、复选框、列表、滑块聚焦时，空格的 KeyDown/KeyUp 在隧道路由中接管，一次按压只切换一次，长按不重复，不点击焦点控件。按住期间切换焦点仍属于原按压；窗口失活时清理状态。文本/搜索/重命名与 IME、编辑控件、菜单/弹出层和对话框保持原有输入语义，Ctrl/Alt/Shift/Meta+Space 不触发应用内播放快捷键；原方向键、音量、Z/X 和 Alt 导航保持原规则。

English: `playback` with `action: "toggle"` shares the main/mini player's unmodified Space service, retaining track, queue and position and the existing pause/release/rematch lifecycle. A held Space triggers once without clicking the focused control. Editing, IME, menus, dialogs and modified Space keep their normal behavior. No keyboard-specific tool or schema field is added.

### 当前显示列表的后续播放来源

用户切换主界面歌曲列表（文件夹、包含子文件夹、艺术家/固定艺术家、专辑、保存播放列表、搜索），或主动改变排序/筛选时，当前曲、位置和播放/暂停状态保持，后续歌曲改从该视图的最终排序/筛选结果接续。仅选中歌曲行不算切源；启动恢复视图、普通扫描/快照刷新和同源内容更新不当作新的浏览意图，不反复重置随机历史。没有歌曲列表的欢迎/艺术家提示页不接管队列；空队列不会因浏览而自动开始播放。

顺序模式中当前曲在新列表时从它的新位置接续（重复 ID 取第一个匹配位置，保留其他重复条目）；不在时从新列表首曲接续。随机模式仅重排新来源的待播部分，不把旧来源历史混入抽选。已有显式“下一首播放/添加到队列”的待播手动项仍优先。跨源时旧当前曲若不在新列表，保留为可返回的历史锚点，但 Next/列表循环跳过它，不能随机抽中它；新列表为空且无待播项时 Next 无操作，当前曲自然结束后停止。上一首仍遵循超过 3 秒先重播当前曲的规则。离线/无法加载歌曲沿用现有跳过及连续失败保护，不引入文件扫描。

切源意图建立时立即使旧 mpv 下一首预加载失效；异步 Rows 结果和服务提交都带代次，过期结果不覆盖较新意图。若 UI 下一首、快捷键、MCP `playback` 的 next/previous 或自然 EOF 先于 Rows 到达，只计算已经捕获的内存来源/排序/筛选输入，不等待异步任务、不在音频回调重新查询数据库或扫描文件。播放列表成员在列表计算准备时通过既有仓库读取一次，同时供后台 Rows 和立即切歌复用。显式 `play_tracks`/UI 重新播放或 `edit_queue jump` 会取消待决浏览切源意图；旧 Rows 仍可显示其视图，但不能再覆盖显式播放队列。

`get_queue.sourceState` 与 `get_diagnostics.queueSource` 兼容新增：

- `context` / `pendingContext`：已生效/待决来源；没有时为 null。对象包含 `kind`、`title` 及对应的 `folderId`/`dir`/`recursive`、`artistKey`、`albumKey`、`playlistId` 或 `query`。
- `revision`：切源代次；`status` 为 `none`、`pending`、`committed`、`cancelled` 或 `empty`（无当前队列，未开始切源）。
- `sourceAnchorIndex`：旧当前曲仅作为历史锚点的零基队列索引，无锚点为 -1；普通历史可由上一首访问，前向及循环不会选到此锚点。该索引随队列编辑调整并随队列持久化，旧配置缺省为 -1。

这些读取不启动播放、解析待决来源、计算 Rows 或创建窗口。继续使用现有播放/队列工具，无新导航或 UI 专用工具，28 个工具及输入字段/范围保持兼容；参数说明同步描述共用业务行为。回归位于 `SourceSwitchTests` 和 `PlayQueueTests`，使用 fake 引擎/端点、内存数据库和真实 Headless 控件验证竞态及状态，不能代替解锁后的真实客户端操作与截图验收。

### 播放时当前歌曲可见性

`play_tracks`、`playback` 的恢复/切换播放/上一首/下一首，以及 `edit_queue` 的跳转或空队列开始播放，与双击、菜单、快捷键共用 `PlayerService.PlaybackStarted`。成功开始、恢复、当前曲重播或自然换歌后，只发出一次定位请求；内部输出重建不会新增请求，也不改变显式暂停释放音频、续播保留位置的行为。

当前可见歌曲表格含目标歌曲时，先记录定位请求起点的实际可见状态。该行原本已完整可见时只更新当前曲标记，不改纵向或横向滚动；原本屏外或部分露出时，先复用 DataGrid 虚拟化实现目标行，再在布局后将行中心尽量对齐实际数据行视口中心（排除表头）。首尾按合法滚动边界停靠，不添加留白。居中决策在请求期间保持，不因中间 ScrollIntoView 已将行带进视口而提前结束。异步替换列表时，等待新列表的可靠布局再判断。打开的队列弹层同样遵循已可见则保持、屏外则居中的规则。不会改排序、筛选、多选、焦点或文件夹展开状态，也不会自动导航离开当前视图。当前视图不含歌曲（包括筛选排除、搜索结果上限等情况）时保留原视图。普通进度、队列编辑、输出状态刷新不发起定位，完成定位后用户可继续浏览其他歌曲。

歌曲表格当前曲使用独立暖琥珀色系的跨列整行背景和边框：浅色主题为浅金底，深色主题为暗棕金底，悬浮时略加强。播放色通过专用语义资源定义，不修改系统强调色；普通选中/多选继续使用主题选中色（当前为蓝色），当前曲同时选中时保留该选中色，并叠加加粗的金色整行边框。键盘焦点仍显示在原单元格，不用播放状态替换选择或焦点。列表、队列和播放栏不再显示占用歌名空间的播放/暂停文字标签或装饰图示，也不保留标签空白；真实播放/暂停按钮保留。列表侧线和队列复用同一播放色系，标题加粗且保持完整标题提示，播放栏保留 16 DIP 歌名。暂停时当前曲保留整行身份；切歌/清空队列及虚拟化复用后旧行高亮清除。播放/暂停状态通过行或标题的 AutomationProperties.HelpText 提供，不占可见布局空间。真实播放状态仍读取现有 `get_status.playing`，当前曲读取 `get_status.track`，不新增视觉样式控制工具或参数。开发版与正式版共用这些 UI 和业务状态。

`get_diagnostics.songVisibility` 和 `queueVisibility` 是兼容性新增，只读取既有控件状态；未创建或已关闭时返回 `created: false`。开发版与正式版同样提供，查询不创建窗口、计算列表、滚动或启动音频。

- `visible`、`currentTrackId`、`containsCurrent`、`currentFullyVisible`：当前控件状态；完整可见按真实行与数据行视口的纵向边界判断，0.5 逻辑像素容差，不要求歌曲表格横向展示所有列。
- `requestedTrackId`、`requestVersion`、`positionPending`、`layoutPasses`、`rowsReady`：最近请求、代次、是否等待异步列表/布局、有限校正次数（最多 6 次）和列表是否就绪。快速切歌只处理最新请求，视图重算/切换、用户输入、关闭窗口会取消旧请求。
- `alignment` 为 `none`、`awaiting-layout`、`keep` 或 `center`；`initiallyFullyVisible` 在可靠布局前为 null，之后记录本次请求的原始判断，虚拟化实现行后也不改写；`centerErrorY` 为当前行中心相对实际数据视口中心的纵向差（逻辑像素），无行布局时为 null。首尾无法居中时可以非零，判断是否完整可见仍以 `currentFullyVisible` 为准。
- `result`：`no-request`、`pending`、`already-visible`、`centered`、`clamped`，或边界/取消原因 `not-in-current-view`、`view-hidden`、`view-changed`、`track-changed`、`user-input`、`queue-changed`、`closed`、`layout-limit`、`row-taller-than-viewport`。原 `revealed` 结果随居中规则改为 `centered` 或 `clamped`。超过有限布局校正或单行高于视口时不保证完整显示，不会无限重试。`result` 是最近请求的结果，`currentFullyVisible` 是查询时的实际状态；用户随后滚走时两者可以不同。

现共 28 个工具（包含智能标签修正与资源批量获取）；播放工具的参数与范围保持兼容；`get_diagnostics` 输入 Schema 仍为空对象并拒绝额外参数，不新增 UI 专用控制工具。Headless 回归在 `PlayingVisibilityTests`，使用真实 DataGrid/队列弹层、跨屏虚拟化、内存曲库和 fake 引擎/端点（含真实发出 `FileStarted` 的模拟自然换歌），不连接 MCP 桥接、不启动客户端、不解码音频。

### 歌曲修改时间与排序

所有歌曲对象（包括 `get_track`、`search_tracks`、队列和播放列表中的歌曲）兼容新增：`mtimeUtcTicks` 为缓存音频文件 mtime 的 .NET UTC ticks 原值；`modifiedUtc` 为带 `Z` 的 ISO 8601 UTC 字符串，未知为 null；`modifiedLocal` 为客户端本地 `yyyy-MM-dd HH:mm`，未知为“—”。CUE 分轨共享源音频 mtime，不使用 CUE 文件、扫描或入库时间。查询不重新读取文件元数据、不扫描、不创建窗口、不启动音频。

`search_tracks` 沿用搜索视图排序，即使带 `albumKey` 也作为搜索结果排序；无偏好默认 Modified（新到旧）。其他基准排序为升序。`reverse` 反转基准顺序，Modified 因此变为旧到新；无效日期双向排末，同时间仍按文件/CUE 分轨号稳定排序。未给 `sort` 时默认沿用保存的方向，显式给 `sort` 时方向默认 false。示例：`{"sort":"Modified","reverse":false,"limit":50}`。现有调用无需新参数，返回分页结构和工具数量（21）不变；搜索顺序现在明确与 UI 服务一致，而非数据库行序。

客户端无排序偏好时，普通曲库采用新默认，手工播放列表与专辑保留曲序；已有保存值（包括旧版无条件写入的 FileName）一律保留。MCP 本次查询排序不改设置、播放队列或手工列表顺序，`get_playlist` 继续按手动顺序返回。

上述四个运行诊断字段为兼容性新增，开发版与正式版同时提供；NativeAOT 的 `dynamicCodeSupported` 为 `false`，启用 AOT 兼容开关的托管构建也可能为 `false`，不能单凭此字段判断发布类型。它们用于核对连接到的实际程序，不能将框架描述字符串当成部署类型枚举。工具数量仍为 21，参数 Schema 无变化。

### 歌词跟随诊断

`get_diagnostics.lyricsPanel` 为兼容性新增，同样适用于开发与正式版本，无额外开关。尚未创建歌词面板时仅返回 `created: false`，查询不会打开窗口、创建面板或读取歌词文件。创建后返回：

- `created`、`visible`、`trackKey`、`loaded`、`synced`、`lineCount`、`offsetMs`。
- `currentIndex`：已显示的零基高亮行，首句之前或纯文本为 -1；面板隐藏期间不刷新此 UI 值，实际进度请读取同次结果的 `status.positionSeconds`。
- `following`、`manualBrowsing`、`pointerHeld`、`locatorVisible`；`resumeAfterMs` 为最后手动交互后的剩余等待时间，按住时即使为 0 也不回中。
- `scrollOffsetY`、`viewportHeight`：Avalonia 逻辑像素；`centerLineTimeMs` 为视口中央最近的歌词行时间（未加歌曲偏移），纯文本/空态为 null。

现有 `playback {"action":"seek","seconds":...}` 即为定位能力：与拖动进度条及左右 ±5 秒共用 PlayerService，显式 seek 立即退出手动浏览、同步可见的时间轴歌词，即使仍在同一句；保留原播放/暂停及 CUE 语义。无需新增歌词 seek 工具。纯文本不自动定位。输入 Schema 的字段、范围及空对象约束保持不变，seek 工具与 `seconds` 参数描述同步说明歌词行为。

用户禁止启动客户端或正在进行游戏隔离验证时，**不要调用 MCP 客户端脚本，包括只读查询和 `--startup-only`**：stdio 桥接仍可能冷启动客户端。此时只运行明确注入模拟引擎/端点的测试；Headless 的内存业务调用不经过 stdio/管道，不启动客户端。

### 艺术家分组诊断

`get_diagnostics.mainLayout` 为兼容性新增，开发和正式版同一实现。窗口未创建或已关闭时仅返回 `created: false`；读取既有窗口的布局状态，不创建窗口、触发布局/展开/导航、访问目录或启动音频。工具总数为 22（含既有智能标签工具），输入 Schema 仍为空对象并拒绝额外参数，无新增 UI 控制工具或参数。

- `windowWidth`、`renderScaling`：主内容区逻辑宽度与窗口实际渲染缩放；宽度单位均为 DIP。
- `navigationWidth`、`navigationVisible`、`navigationCollapsed`、`preferredNavigationWidth`、`navigationMinWidth`、`navigationMaxWidth`：导航实际宽度、可见性、图标折叠状态、记忆的展开宽度及当前预算范围。
- `contentWidth`、`songPanelWidth`、`songPanelVisible`、`songMinimumWidth`、`artistPanelWidth`、`artistPanelVisible`、`lyricsPanelWidth`、`lyricsPanelVisible`：右侧内容及各面板实际布局；隐藏控件的旧 Bounds 不代表当前占用，须结合 visible 字段读取。
- `splitterWidth`、`splitterVisible`、`splitterDragging`：导航分割条实际命中宽度、可见性和拖动状态。
- `automaticWidthPending`、`lastMeasuredContentWidth`、`lastMeasuredFolderCount`、`automaticWidthResult`：最近一次用户展开后的可见目录测量，不包含目录名或路径；结果为 `none` / `cancelled` / `stale-expansion` / `grown` / `grown-to-limit` / `at-limit` / `already-fits`。计数只含祖先已展开的文件夹节点，包含分组，与 folderNavigation 的全树统计不同。
- `navigationOverflow` / `songOverflow`：导航文字 / 主歌曲列表标题原位浮显的兼容追加诊断，不含目录名或内容。`visible` / `pending: false` / `reason`、`naturalWidth` / `visibleTextWidth`、`wrapped`、`overlayWidth` / `overlayHeight`、`hitTestVisible: false`、`delayMs: 0`、`automaticReading` / `readingOffset`（横向逻辑像素）。追加 `rowHeight` / `borderThickness: 0` / `readingAxis: "horizontal"`；`wrapped` 保留并恒为 false。兼容追加 `theme` / `background` / `foreground` / `contrastRatio` / `foregroundAdjusted`，记录最近一次实际主题和不透明合成后的配色及对比度，不含文字。只读取既有状态，不触发测量或浮显；查询不会显示或创建窗口。

导航内文件夹、播放列表、固定艺术家和内置分组共用名称/计数模板。展开导航中，仅被实际裁剪的名称在鼠标移入的同次 PointerMove 内立即原位浮显（无计时器延迟）；判定同时检查完整字形宽度、文本分配区和各祖先视口/裁剪区，深层缩进或整个名称宽度为 0 时可由悬停原行/图标触发。计数自身被截断且鼠标位于计数上时显示该计数。浮显只复制对应文本，图标及其他字段留在原行；字体链（含微软雅黑）、字号、字重、颜色、字距、有效透明度保持，背景按原控件 ActualThemeVariant 显式解析资源，再将实际祖先背景及选中/悬停色合成为不透明底色；Mica 使用对应主题的实色近似，避免混用默认浅色资源。原前景合成后对比度低于 3 时才选用可读的深/浅前景保护，字体不变。完整可见的文字不显示浮层；图标折叠模式保留原图标名称提示。

导航文字和主歌曲列表所有被截断的文本列（标题、艺术家、专辑、时长、文件名、修改时间、格式及四个智能标签列）共用 `RowTextOverflowReveal`。按鼠标所在单元格选择文字，支持列重排和横向滚动。浮层高度和顶部对齐真正绘制背景的模板层（导航 PART_LayoutRoot / 歌曲 BackgroundRectangle），不使用文字容器高度；无 border 或阴影，原文字起点保持，文字末尾始终保留 32 DIP 不透明背景空白，与右侧其他字段隔开。空白计入边缘放置预算，超长文字滚动时也从文字视口扣除，持续留白。歌曲底色合成实际整行 Rectangle 的 Fill 和有效 Opacity，匹配普通选中、未选中悬浮、当前曲暖琥珀、当前曲同时选中的蓝底；原行琥珀边框和单元格焦点轮廓通过浮层裁剪保留，不向延伸部分添加边框。普通名称保持一行和原文字基线/起点；靠近右边缘时先在客户端与显示器工作区交集内向左放置。全文仍超宽时，以原字号单行缓慢横向循环阅读，首尾留停顿，始终保持行背景高度。完整显示的文字不弹全文浮层；主列表以外的播放栏和队列提示沿用原行为。浮层无焦点、无鼠标捕获且不参与命中，点击/双击/右键/滚轮仍作用于原控件；鼠标移出原单元格、滚动、拖分割条、折叠、刷新、文字/容器变化、窗口 resize/移动/失活/关闭会清理浮层和阅读计时器。悬停不调整面板宽度、不改变选择或展开偏好。

使用：导航与右内容之间有细线和六 DIP 拖动区，悬停/键盘焦点有反馈，可左右反复调整。展开目录后按实际字体、图标、计数和层级适度增宽，只增长且受窗口 45% 及歌曲空间预算限制；收起不强制缩窄，手工拖动取消待处理请求，普通布局更新不会重新抢占宽度。临时定位展开与恢复不修改收起偏好、不自动增宽。设置按钮位于主窗口顶栏右侧，系统窗口按钮保留独立预留区。

导航展开最小宽度 160，歌曲区域至少 260（扣除左右边距后可用 244）；艺术家和歌词侧栏在小窗口分别可缩至 120 / 180，防止固定辅助宽度把主列表挤没。折叠为图标时仍保存展开宽度；0、负值、非有限值或非法 JSON 导航字段单独恢复为 230，过大值按窗口预算校正，不重置其余快照。有效自定义宽度保留；临时缩小窗口不覆盖记忆宽度，扩大后重新应用。

English: The visible six-DIP navigation splitter resizes both ways. Expanding a folder can grow the pane once using the current font and only expanded visible branches, bounded by the window and song-area budget. Collapsing does not shrink it; manual resizing takes priority. Settings is in the main top-right toolbar. Clipped navigation names reveal in place immediately in the same pointer move using the original typography and row colour; fully visible names do not. The backdrop resolves the source's actual theme explicitly and composites its ancestor/row colours onto an opaque theme base, including a solid approximation for native Mica. A contrast guard changes only an unreadable foreground. The overlay is click-through, never takes focus or resizes the pane, and closes on input/layout/lifecycle changes. Navigation and all main-list song text columns share a borderless row-height continuation aligned to the actual painted row layer, with 32 DIP of opaque trailing clearance. The hovered cell selects the field, including smart-tag templates. Clearance is reserved during edge placement and horizontal reading. Song fills include the DataGrid background Rectangle and its effective opacity; original playback/focus outlines remain visible, with no new outline on the extension. Edge placement stays inside the client/monitor work area; exceptionally wide text reads horizontally at the original size without wrapping or growing the row height. `mainLayout.navigationOverflow` and `mainLayout.songOverflow` report existing state and last composited palette/contrast without names or side effects; additive fields `rightClearance=32`, `textViewportWidth` (overlay width minus clearance, zero when hidden), and `column` (active song-column Tag, null for navigation or when hidden) describe the separation and hovered field; `delayMs` is 0 and `pending` remains false for compatibility. The 24-tool catalog and empty diagnostics input schema remain compatible.

`MainWindowLayoutTests` uses actual Headless mouse down/move/up, real window scaling at 100/125/150/200%, JSON round trips, memory library/fake audio, and Skia renders in light/dark themes. No decoder or endpoint write is used. Set `JEEKMUSIC_TEST_ARTIFACTS` to save the four rendered layout PNGs; the test substrate substitutes for Windows Mica only during Headless rendering.

`NavigationOverflowTests` adds actual Headless hover/click/double-click/right-click/wheel, clipped ancestor viewports and zero-width text, Chinese/nested folders and English playlists, short/long names, count opacity, selected/unselected rows, 100–200% render scaling, lifecycle cancellation, text/container refresh, scroll and resizing, exceptionally long reading, and Skia visual captures. `SongOverflowTests` additionally checks actual song/continuation fill pixels, row height/baseline, borderless surfaces, retained playback outline, short/fitting titles, column resize, recycling, click-through selection and keyboard/wheel cancellation at 100–200% scaling. Tests await the complete async dispatcher operation and use memory library/fake audio only; no native playback or MCP bridge is required. `JEEKMUSIC_TEST_ARTIFACTS` also saves the overflow captures.

`get_diagnostics.artistList` 是兼容性新增，开发/正式版本同样提供。窗口未创建或已关闭时仅返回 `created: false`；查询不创建窗口或控件。窗口已创建后返回：

- `created`、`visible`、`artistCount`；`groups` 按显示顺序给出 `letter`、`firstIndex`、`count`，索引均为过滤后的零基艺术家位置，不计标题。
- `currentLetter`：视口顶部第一条仍可见的艺术家（含其组标题）的现有 `IndexLetter`，空表/尚无布局为 null。仅余 0.5 个逻辑像素及以下的行不计入顶部；末组无法顶齐时仍以实际顶部为准，不代表所选艺术家或上次点击目标。
- `firstVisibleIndex`、`lastVisibleIndex`：实际已布局且与视口相交的艺术家范围；无布局/空表为 -1。`realizedCount` 是虚拟化实现的容器数量，不是全库数量。
- `scrollOffsetY`、`viewportHeight`：Avalonia 逻辑像素；`positionPending` 表示索引点击后的有限布局校正尚未完成。隐藏期间不主动滚动/刷新可见范围，这些位置字段保留上次布局值；源变化清空旧位置，重新显示后按新布局更新。

工具数量仍为 21，`get_diagnostics` 输入 Schema 仍为空对象并拒绝额外参数，没有新增控制工具。Headless 测试直接调用注入模拟服务的内存 McpTools，不连接 stdio 或命名管道；游戏期间仍禁止任何可能冷启动的 MCP 桥接。

使用：艺术家栏按 A–Z / # 显示组标题；滚轮、触摸、拖动滚动条或键盘导航时查看顶部“当前字母 / Current letter”和右侧高亮。点击右侧字母尽量将组标题置顶；末尾内容不足一屏时，高亮显示真实顶部的组。索引跳转和普通滚动不会改变当前选择或播放。数字、符号与未知艺术家遵循现有规则归 #；搜索仍使用原搜索页，智能筛选会刷新艺术家及索引。

### 文件夹展开诊断

`get_diagnostics.folderNavigation` 是兼容性新增，开发/正式版本同一实现，无额外开关、无新增工具；当前共 28 个工具；该诊断的空对象输入 Schema 不变。查询只读取当前内存导航状态，不创建窗口、恢复选中、展开目录或启动音频。窗口尚未创建/已关闭时 `created: false`，策略和已载入的偏好统计仍可读取，树节点计数为 0。

- `defaultExpanded: true`、`persistence: "device-local-ui-snapshot"`、`keyVersion: 1`。
- `automaticNavigation: "preserve-collapsed"`：恢复选中项、普通导航/历史、刷新/扫描不打开已主动收起的文件夹祖先。
- `explicitLocate: "temporary-reveal"`：显式“定位正在播放”临时打开所需祖先，不删除收起偏好；下次树重建/重启重新应用。
- `collapsedPreferenceCount`：所有已记录收起的节点数，包含文件夹分组，以及因筛选/无歌曲/离线暂时没有显示的目录；不因隐藏丢失偏好。
- `nodeCount`、`expandedNodeCount`：当前过滤后的文件夹树逻辑节点总数/展开数，包含分组及叶节点，**包括被收起祖先遮住的子节点**；不是屏幕可见或已实现容器数。
- `temporarilyExpandedCount`：有收起记录但当前临时展开的节点数。输出不含目录路径或额外音乐身份。

使用：文件夹分组和各层目录默认展开，新扫描目录同样展开；点击箭头、标题双击或键盘展开/收起只更新操作的节点。主动收起后，正常退出并重启仍保留。先前旧版 `expandedNav` 未记录明确收起意图，不据其缺项推断收起；旧目录采用新的默认展开。偏好保存在本机 `snapshot.json.collapsedFolders`，不写音乐目录或 Android 同步数据；不新增开关或 UI 提示字符串。

English: Folders expand by default, including newly discovered directories. Your explicit collapses are remembered on this device across refresh, filtering and normal restarts. Parent and child preferences are independent. Locate playing temporarily reveals ancestors without clearing those preferences; the next tree rebuild restores them. Artist and playlist groups keep their existing behavior.

Headless 模拟验证直接调用内存 McpTools；禁止客户端启动期间，不执行 stdio/命名管道桥接，即使只是 `get_diagnostics`。

上一首/下一首的限定模拟回归位于 `TrackNavigationTests`：使用注入的 FakeEngine、FakeEndpointVolume、临时空文件及 Headless 窗口，内存调用 MCP，不启动客户端或 MCP 服务，不解码音频、不访问真实音频设备。覆盖暂停/播放中切歌、3 秒阈值、CUE、随机/循环和边界、加载/seek 失败、连续切歌事件及输出门控。全局快捷键和 SMTC 的真实系统分发仍需在允许客户端及音频测试时验收。

```powershell
# RID 构建避免向正在使用的根 bin/ 执行日常 staging；只运行指定模拟类。
$env:JEEKMUSIC_DATA = Join-Path $env:TEMP ('jeek-navigation-tests-' + [guid]::NewGuid().ToString('N'))
dotnet build desktop/tests/JeekMusic.App.Tests/JeekMusic.App.Tests.csproj -r win-x64 -p:SelfContained=false -p:PublishAot=false
dotnet test desktop/tests/JeekMusic.App.Tests/JeekMusic.App.Tests.csproj --no-build --no-restore -r win-x64 -p:SelfContained=false -p:PublishAot=false --filter FullyQualifiedName~JeekMusic.App.Tests.TrackNavigationTests
```

### 音量输出语义

原 `get_status.volume` 保留数值字段，表示端点读数（不可读时为 0 占位，**不能把它当作真实值**）；`muted` 只表示应用静音。`get_status.output` 和 `get_output.volumeState` 提供同样的详细对象：

- `semantics: "endpoint-master"`、`muteScope: "player"`。
- `actualDeviceId`：绑定给 WASAPI 的物理端点 ID；`device: "auto"` 仍表示用户选择跟随默认。
- `endpointVolume` / `endpointMuted`：设备当前读数，不可读为 `null`；不等于应用静音。
- `volumeAvailable`：当前能否写端点音量。`hardwareVolume` / `hardwareMute`：硬件支持，未知为 `null`。独占无硬件音量时端点软件音量不影响实际响度，不能以滑块数值声称独占响度。
- `sessionVolume` / `sessionMuted`：本进程默认会话的 Windows 合成器状态，未知为 `null`；`sessionPolicy: "preserve-external-block-exclusive"`。正常新会话为 100%，已有用户衰减/静音保留；请在合成器中恢复后再进入独占。
- `hardwareVolumeConfirmationRequired`：独占会绕过软件音量或软件静音时，用户需先用物理旋钮确认安全音量，再调用 `playback` 的 `resume` 或点击播放。切换设备/模式会重新要求确认；此确认不能绕过读取错误或会话衰减。`next` / `previous`（包括上一首回到开头）不能完成此确认。
- `outputPending`、`blockReason`、`diagnostic`：保护门控和读取/写入错误，诊断包含 Core Audio 操作及 HRESULT。修复设备后显式 `resume` 重试，不自动恢复播放。`endpoint-write-failed`、`endpoint-read-failed`、`hardware-support-unreadable`、`session-attenuated-or-unreadable`、`hardware-volume-confirmation` 等原因可用于诊断。

`set_output` 若进入独占被会话策略拒绝，返回 `isError`，原模式保留。已接受的异步重建仍需轮询输出状态。音量、静音和默认设备每 250ms 只读同步；窗口在托盘时同样更新。启动、模式/设备切换和退出均不写历史端点音量。旧设置中的 `volume` / `sharedVolume` / `exclusiveVolume` / `sharedDeviceVolumes` 被忽略并在保存时移除。

## 日常调试

仓库工具仅需 Python 3 标准库；从仓库根目录执行：

```powershell
python desktop/tools/mcp_client.py --list
python desktop/tools/mcp_client.py get_status
python desktop/tools/mcp_client.py search_tracks '{"query":"zjl","limit":10}'
python desktop/tools/mcp_client.py play_tracks '{"trackIds":[123,456]}'
python desktop/tools/mcp_client.py playback '{"action":"pause"}'
python desktop/tools/mcp_client.py get_logs '{"kind":"playback","lines":30}'
python desktop/tools/mcp_client.py --data "$env:TEMP/jeekmusic-mcp-debug" get_diagnostics
python desktop/tools/mcp_client.py --exe desktop/artifacts/publish/JeekMusic.exe get_status
```

`123`、`456` 应替换为搜索得到的真实 ID。不加参数默认调用 `get_status`。工具失败时脚本退出码为 1；正常为 0。需要连续调用时，可从 `desktop/tools/mcp_client.py` 导入 `McpClient`，在一个 `with` 会话里调用 `client.call(name, arguments)`。

## 协议与验证

遵循 [MCP stdio 传输](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)、[初始化生命周期](https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle)及 [tools 协议](https://modelcontextprotocol.io/specification/2025-11-25/server/tools)。支持协商 `2025-11-25`、`2025-06-18`、`2025-03-26` 和 `2024-11-05`；不支持的版本返回 `2025-11-25` 供客户端决定是否继续。必须先 `initialize`，再发送 `notifications/initialized`；支持 `ping`、`tools/list`、`tools/call`。未声明 resources、prompts、订阅或服务端主动请求能力。

消息使用 UTF-8 单行 JSON-RPC；stdout 仅输出协议消息，转发错误写 stderr，播放器日志仍写文件。单条消息上限为 1 MiB 字符；超限或损坏的 UTF-8 连接被关闭。无需 SDK 反射或动态类型生成，兼容 Native AOT。

```powershell
dotnet test desktop/JeekMusic.slnx
python desktop/tools/test-mcp.py

# 可选：同时使用官方 Python SDK 验证握手、工具 schema 和调用
python -m pip install mcp
python desktop/tools/test-mcp.py --sdk

# 对正式 Native AOT 包运行相同的启动诊断（仍会启动真实客户端）
python desktop/tools/test-mcp.py --exe desktop/artifacts/publish/JeekMusic.exe --sdk

# 构建往返、旧运行时污染迁移及真正 EXE/发布包冷启动
python desktop/tools/test-build-isolation.py

# 显式选择真实共享音频/播放/队列验证（静音 WAV 也会占用设备）
python desktop/tools/test-mcp.py --audio

# 仅在允许中断其他程序声音时，额外验证真实独占切换
python desktop/tools/test-mcp.py --audio --exclusive

# 完全不启动客户端的构建与静态产物检查
python desktop/tools/test-build-isolation.py --build-only
```

`test-mcp.py` 默认只验证真实 EXE 路径/运行诊断、工具目录、冷启动、stdio 关闭退出码及输出和正常退出，不发播放或输出切换命令。`--startup-only` 保留为默认行为的显式别名。`--appearance` 在临时数据目录中额外验证主题读取、切换及恢复默认设置，Desktop CI 在各构建产物上显式启用该选项。`--sdk` 可叠加验证协议与参数 Schema。`--audio` 才额外验证静音 WAV、多客户端、中文/分页、曲库、播放列表、播放、队列、日志、错误校验、重启后应用静音恢复及共享输出；`--exclusive` 必须同时指定 `--audio` 才能打开真实独占设备。构建隔离脚本使用同样的显式选项规则，默认传入 `--startup-only`。

**静音 WAV / 应用静音仍会打开 WASAPI 设备，独占能中断游戏等其他程序声音。** 独立数据目录只隔离曲库和单实例，不隔离物理音频设备。默认启动诊断也会启动 GUI 并读取系统音频状态；用户要求禁止启动或正在处理游戏失声时，不运行任何 EXE/MCP（包括 `--startup-only`、`mcp_client.py` 的只读命令）。仅可编译/静态检查和确认使用模拟端点的测试。测试结束后只清理自己的播放器，不激活窗口或使用正式曲库；`show_window` 的激活行为不在后台测试中调用。


### 自动匹配音频格式

最终交互仅共享/独占模式及“共享模式自动匹配歌曲格式”开关；菜单中该开关缩进归于可直接选择的共享模式，独占单列，独占时共享开关保留选中偏好但禁用，不提供手动采样率、位深、声道列表。播放栏保留文件格式、共享/独占、已重采样和警告标记，其中采样率统一为“源采样率 → 实际设备采样率”，相同也显示两端；摘要区左键、右键及键盘激活均打开同一菜单，本身不更改输出；菜单只读列出歌曲和设备的采样率、有效位深/容器位深、声道与可靠布局，格式摘要菜单不含设备选择；输出设备按钮的完整菜单仍以系统默认设备和具体设备项开头，保留原有顺序和选择行为。模式/设备只在选择对应菜单项时改变。输出重建和不可读状态使用占位，不用请求值充当实际值。

推荐控制：

```json
{"automaticFormat":true}
{"automaticFormat":false}
{"exclusive":true}
{"exclusive":false}
```

开关开启后，共享模式按完整元组（采样率、样本类型、容器/有效位、声道数量、声道掩码）探测并选择，绝不将逐字段“支持”拼成未经驱动验证的组合。优先源采样率，再优先已知源布局，在可用组合中保留源精度：16 位整型有可行 16 位则使用；24/32 位整型优先不降低有效精度，24 有效位装在 32 位容器与真实 32 有效位明确区分。未知/有损/浮点源不编造原始 PCM 位深，默认优先设备可行的 24 位有效精度，必要时再转换并报告。

声道布局来自已加载解码器的明确 `audio-params/channels`，mono/stereo 可安全识别；5.1 与 5.1(side) 区分。首次加载保持静音/暂停，拿到可靠布局后若有必要，再切换设备并重开流；确认完成才继续播放。只知道“6 声道”等数量时不推断通用掩码，保留当前扬声器布局，标明布局未知和必要声道转换。已知源布局直接输出不可行时，使用设备当前布局并报告转换；原采样率不可行时保留可用率并明确报告重采样/精度降低。独占仍交给播放内核自动协商，多声道未知布局不强套固定掩码。

关闭开关仅停止后续自动匹配，不立即改变设备格式；本客户端已持有的临时格式仍在随后显式暂停/结束/释放时按所有权保护恢复。暂停时开启仅保存偏好，续播才匹配；进出独占不改写保存的共享开关。旧版无偏好默认为关闭；本轮未发布预览配置中的 auto 迁移为开启，manual/system 迁移为关闭，丢弃旧手动率，绝不据旧手动值写端点。本轮早先的 Desktop 工作流均未发布成功，因此新增的 sampleRateMode/sampleRate 手动控制参数未对外正式发行，最终 Schema 删除这些预览参数并拒绝它们；此前正式版 device/exclusive 调用保持兼容，这些输出参数变更不增加工具；当前随智能标签修正与资源批量获取共 28 个工具。

共享自动格式是临时配置：每个物理端点首次实际写入前，保存当时真实 Windows 设备默认格式与混音格式的完整原始结构，不使用 factory default、硬编码 48k/16/2 或其他端点快照。显式暂停（界面、媒体键、快捷键与 MCP 共用业务）先静音并关闭流，恢复基线，保留歌曲/队列/CUE 精确位置；暂停 seek 只更新保存位置。续播重新读取当前基线并匹配，确认真实输出后继续。切歌和内部重建不恢复；自然队列结束、清空、正常退出、释放旧设备和进入独占恢复。独占本身不改共享格式，暂停仅释放其流。

恢复前设备与混音完整格式必须都等于本客户端最近成功写入值，否则保留外部修改并放弃旧基线；暂停期间的系统编辑成为下一次播放的新基线。每端点协作互斥租约阻止其他新版 Jeek Music 实例相互写入/回滚。恢复失败保留可重试基线并显示诊断，进程退出释放租约；异常崩溃/强制结束无法保证恢复。旧版本已经改过的历史原配置无法追溯，升级只从新功能首次写入前的实时配置捕获，不猜测旧默认。系统独立程序不遵循租约，检查与写入之间仍受 Windows 非公开接口的并发限制。

`get_output.audioFormat` 与 `get_diagnostics.output.audioFormat` 使用同一业务状态，开发与 NativeAOT 正式版一致：

- `outputState` 同时加入 `audioFormat` 和兼容摘要 `sampleRate`：`pending` 表示输出重建/安全门控，优先于 `idle`；`idle` 表示已释放输出；`active` 表示已加载输出流，不等同于正在播放。判断使用业务 `OutputPending` / `IsIdle`，不能只根据 `playing=false` 推断设备空闲。
- `displaySummary` 与播放栏完整文本一致；空闲时显示源采样率、共享/独占及“输出空闲”，不显示源→输出转换箭头；tooltip/格式菜单明确列出设备默认格式，并解释没有活动输出，默认格式不表示正在重采样。加载期间显示源→…，有输出流时继续显示真实源→输出。`resampled` 同时检查解码到客户端流及源到实际端点的采样率变化，输出重建时不提前宣称重采样；`hasWarning` 覆盖格式失败、转换/回退及输出安全门控，提示和右键保留详情。以上为兼容新增的查询字段，控制参数与工具数不变。
- `temporaryFormat` 包含 pausedOutputReleased、restoreStatus（none/active/restored/external-change/failed）、restoreReason、diagnostic、ownershipPolicy，以及 owners 中每个端点的 baselineDevice/baselineMix/lastAppliedDevice/lastAppliedMix。`get_status.idle` 现在也可表示已释放输出但仍保留歌曲/队列/位置的暂停状态。
- `automaticFormat` 为保存的共享偏好；`activePolicy` 为 windows-current/shared-automatic/exclusive-native。
- `source` 包括 sampleRate、bits（未知为 null）、precision、channels、channelMask、layout。bits 来自可靠整型元数据；precision 对已知有损编码为 lossy-not-applicable，已确认的 PCM 浮点源为 float32/float64，无可靠整数位深为 unknown，整数源为 integer-metadata。MP3 源显示“位深不适用（有损编码）”，无损/PCM 读取不到位深才显示“位深未知”；解码器 floatp 不会被冒充为原始浮点源或设备位深。
- `clientStream` 为 mpv 实际客户端流 rate/sampleFormat/channels，仅用于流诊断；float 不构成设备为 32 位的证据。
- `actualDevice`：输出空闲时为 null；有输出流时，共享使用独立 `IPropertyStore.PKEY_AudioEngine_DeviceFormat` 读回的真实端点 sampleRate/containerBits/validBits/sampleKind/channels/channelMask/layout；独占实际流率与声道可读，但播放内核不公开其最终有效位深/布局时为 null，UI 明确显示未知，不冒用共享默认值。
- 空闲时 `audioFormat.applied`、`sampleRate.applied` 与 `audioFormat.resampled` 为 false，`sampleRate.actualRate` 为 null。读取空闲设备配置的旧调用方应改读 `windowsDeviceDefault` / `windowsMix`，不能再把静态默认值当作当前播放输出；字段仍允许 null。恢复失败等真实诊断仍保留警告。本次只新增输出状态字段并澄清空闲值，工具数和输入 Schema 不变，`get_output` 与 `get_diagnostics` 共用实现。
- `windowsDeviceDefault` 为 Windows 端点持久格式，`windowsMix` 为新 IAudioClient.GetMixFormat 读取的当前混音格式，二者与客户端流分开。
- `selected` 为自动策略选中且经过完整组合探测的目标；`supportedFormats` 为完整元组数组。范围是标准 8–768 kHz，另加源/当前率，只探测已知源布局和设备现有布局；Windows 没有通用的所有自定义采样率穷举接口。
- `applied` 表示目标元组已通过实际端点及混音率/布局读回、流重建完成且无格式失败；`conversion` 说明重采样、精度或布局回退，`diagnostic` 为写入/读回失败，`capabilityDiagnostic` 为接口/设备查询限制。不能把开关已选中当成已生效。
- 兼容摘要 `sampleRate` 保留 mode(auto/system/native)、requestedRate、actualRate、mixRate、applied 及能力率列表；完整位深与布局判断请使用 audioFormat。

共享写入通过 Windows 非公开 IPolicyConfig.SetDeviceFormat 实际修改端点与混音格式，影响同端点其他应用；随后独立读取文档化 PKEY 设备格式与新客户端混音格式验证。失败尝试恢复完整旧格式，保留可用播放并显示实际状态。每首共享自动歌曲都核对完整格式，包括相同采样率但不同位深/布局，避免预加载绕过匹配；自动模式不跨曲预加载，因此可能有短暂间隔。外部更改只更新诊断，不在监视循环中无限抢写；下一首或显式重新开启/切换模式时重新匹配。

真实验收曾确认：Windows 设置在页面已打开时可显示旧采样率，重新打开后与 44.1 kHz 端点读回一致；另一次 48 kHz 偏离的真实原因是独立硬件测试恢复旧格式，不能混同为页面缓存。已增加真实测试的其他客户端运行拦截，并使普通单元测试默认写入临时数据/日志目录，避免模拟设备日志污染用户日志。

验证命令（先关闭所有其他 Jeek Music 客户端；隔离数据并不隔离物理端点）：

```powershell
# 独立只读诊断，不启动客户端、不改变格式：
python desktop/tools/read-audio-format.py
# 显式真实硬件验证：共享 48/16 → 48/24 → 44.1/24 源（按驱动确认精度回退）→ 48/24 → 44.1/16，含暂停恢复完整基线/原位续播、关闭开关及独占返回：
python desktop/tools/test-sample-rates.py --exe bin/JeekMusic.exe --audio --exclusive
```

脚本使用零值 PCM 和临时曲库，客户端/MCP结果与独立 Python Core Audio/PKEY 读取交叉核验。结束先关闭自己的流，检查客户端已恢复完整原端点/混音快照；失败清理仅在没有其他 Jeek Music 客户端且格式仍等于测试最后一次成功应用值时恢复，未知外部变更与新客户端均拒绝覆盖。结果在 desktop/artifacts/sample-rate-verification/wasapi.json。静音仍占设备；禁止音频测试时不得运行。可另用 JEEKMUSIC_TEST_REAL_AUDIO=1 显式执行受相同其他客户端运行检查约束的真实端点单元测试。常规 dotnet test 不修改设备。


本机 STAX S5 实测：精确驱动组合接受 44.1 kHz/16 位、48 kHz/16 位、48 kHz/24 位及 96 kHz/24 位；当前精确查询不接受 44.1 kHz/24 位或 24 有效位/32 位容器的 44.1 kHz 组合。程序在源率优先策略下对 44.1/24 源采用可用 44.1/16，并显示精度转换；48/24 源实际端点为 24 位，已用独立 Python IPropertyStore 和 IAudioClient 读回验证。同采样率 48/16 → 48/24 的自然换曲也通过，未被采样率相同的早退逻辑跳过。上述是此端点当次探测结果，不硬编码为所有设备的能力。


显示名称统一为 **Jeek Music**。初始化的 `serverInfo.title` 使用该显示名称，稳定协议标识 `serverInfo.name` 仍为 `JeekMusic`；工具 ID、参数 Schema、管道名、数据目录、EXE 名称及已有连接配置不变。


## 局域网同步（生产与开发版同套服务）

- `lan_sync_status {}`：只读，返回 `enabled/port/problem/protocol/invitationActive/lastOperation/bytesServed/sharingMode/libraryFolderCount/sharedFolderCount/addresses/roots/devices`。`sharingMode=library`，全局服务开启后自动共享所有登记曲库目录及后续新增目录；离线目录保留并标 available=false。sharedFolderCount 含离线目录，服务关闭时为 0；roots 保留永久撤销记录，enabled 是有效身份绑定，不再是单独开关。不会返回邀请、令牌、令牌 hash 或私钥。
- `lan_sync_control {"action":"start"}` / `stop`：启动或停用 TLS 服务。start 可选 `port`（整数 0–65535，0 由系统选择空闲端口）；省略时使用保存的端口，首次为 39843。只有 start 接受 port；修改监听端口前先 stop。默认不启动，停用中断连接与计划，并清理经所有权核验的自建 Windows 防火墙规则。非回环启动先自动配置精确程序/实际 TCP 端口/绑定地址，覆盖所有网络配置文件和任意远端来源；失败状态与监听分开，不改路由/UPnP。
- 兼容旧 `lan_sync_control {"action":"share","folderId":1}`：服务开启时只查询登记目录的自动 rootId，返回 enabled=true、sharingMode=library、deprecated=true；不会启动已关闭的服务。旧 `unshare` 仍在 Schema 中接受，但总是返回明确错误，提示使用 stop 全局关闭；不能用它排除单个目录。未登记目录、父目录或任意磁盘路径不能共享。
- `lan_sync_control {"action":"invite","host":"192.168.1.7"}`：生成 5 分钟、单次有效邀请，含地址、证书指纹和随机授权值。可选 `includeQr:true` 同时返回内存 `qrPngBase64`，使用设置界面同一编码器，并异步校验地址不是 loopback/未指定/广播/组播（DNS 解析必须为可用 IPv4）。不传时保持旧文本邀请兼容。文本和二维码均是敏感凭证，只向要配对的手机私下传递，不写日志、截图或报告；`invitationActive` 只报告是否仍有效。
- `lan_sync_control {"action":"revoke","deviceId":"..."}`：撤销设备。既有 TLS 连接每个请求重新检查授权，后续读取被拒绝；已下载的文件不删除。

所有工具 Schema 禁止额外参数，action 为枚举；share/unshare 要求 folderId，invite 要求 host 且服务已经开启，revoke 要求 deviceId。沿用正常业务服务，不存在开发专用传输入口。完整产品契约、限制及隔离验证见 [局域网同步](../../docs/lan-sync.md)。


智能分类 v5 的采样/重试契约、渐进迁移、生产等价校准提取及防泄漏评估见 [analysis-v5](../../docs/analysis-v5.md)。`explain_analysis` 和本地审核导出复用 `SmartTagService`，标题强制古典和手工优先保持不变；该工具及新增可选 reason 在开发版与正式版完全共用。

### 独立安静维度（规则 v6）

`CALMNESS` 是第四维，`CALM` / `NON_CALM` 显示为安静 / 非安静。`set_smart_tags` 的可选 `calmness` 接受这两个值或 `AUTO`。旧参数、原三维、整批校验及回滚不变。`get_track` 与列表的 `tags.calmness` / `tagSources.calmness` 无结果时为 null；`explain_analysis` 的 automatic/final/sources 使用大写 `CALMNESS`。

`explain_analysis.calmness` 给出有效窗数、全局支持比例、最弱片段支持比例、强动感窗比例、全部阈值和无结果原因。Rules v7 的 `supportDefinition=strict_or_relative_per_window` 表示逐窗对严格分支与相对优势分支取并集；`strictSupport` / `relativeSupport` 可重叠，不能相加。新增 `segments[]` 含 startMs/endMs/windows 和三个支持率，阈值新增 relativeCalmFloor/relativeEnergyCeiling/relativeEnergyToCalmCeiling；已有字段保留，support 表示当前版本的实际决策支持。`acousticFeatures` 暴露已有 BPM、起音率、谱质心和响度代理等诊断（`usedForCalmness=false`），v5 的范围为最长解码片段，非标准整曲响度。所有数值均非校准概率。输入 Schema 不变，无新必填参数；开发和正式版使用同一实现。规则见 [v7 改进与验证](../../docs/calmness-v7.md)，维度和同步兼容见 [v6 契约](../../docs/calmness-v6.md)。

`search_tracks` 新增可选 `tags` 字符串数组（最多四个，每维最多一个）：如 `{"tags":["CALM","NON_SPORT","INSTRUMENTAL"]}`。复用 UI 的 AND 筛选，返回筛选后 total，分页前筛选；省略或空数组不筛标签。不更改用户筛选偏好；同维重复或互斥标签报错。未分析/失败歌曲不匹配安静或非安静。原调用仍可用。

审核导出提供第四维的 `?` 待人工标注；分组评估支持四维，旧三维输入的安静维度计为 unknown，绝不从旧 QUIET 或非运动推导人工标签。两种构建共享同一 Schema 和业务实现。


## 按需运动诊断（diagnose_analysis）

第 28 个工具 `diagnose_analysis` 复用正式 `AnalysisDiagnostics` 服务，在开发版和 NativeAOT 完整提供相同能力。`start` 必须指定单个 `trackId`，可选 `budgetSeconds` 为 15–180（默认 60）；无全库范围。单任务防重入、立即返回，生产模型最多 5 个独立片段/50 秒选段，另有按需最多 3 个独立 30 秒节奏上下文；模块重试最多三次。`status` 只接受 action，返回状态、完整性、耗时、类表及生产证据。`result` 只接受 action 与必需的 `segmentIndex`（0–4），返回该片段包络、起音强弱/间隔、自相关所有候选和实际同窗 521 类响应。`cancel` 只接受 action，协作取消，丢弃部分结果；总预算到达报 `budget_exhausted`。取消不写失败缓存，可显式重试；MCP 断开后任务仍受预算约束，可由另一连接控制。

不播放、不写音频临时文件、不上传、不写缓存/标签、不改筛选或用户分析设置；离线/过期录音拒绝。结果仅保留内存中一首，下一次开始或退出时清除。原 `explain_analysis` 保持纯缓存只读；新诊断不会把旧缓存伪装为新增特征。起音间隔不等于音乐拍间隔，自相关峰/生产 BPM 峰比不是概率。使用、字段来源、半倍拍限制与六录音实验见 [运动诊断 v1](../../docs/workout-diagnostics-v1.md)。

## 运动分析 v6 / Rules 8

`analyze_tracks`（第 28 个工具）调用生产分析及原子缓存/自动标签提交，普通版与 NativeAOT 同套实现：

```json
{"action":"start","trackIds":[1206,1127],"budgetSeconds":60,"force":false}
{"action":"status"}
{"action":"cancel"}
```

`start` 必须给出 1–20 个不同且当前在线、签名有效的 trackIds；budgetSeconds 为整个批次的 15–180 秒（默认 60）。force 默认 false：跳过已完成的当前版本，复用完整且签名匹配的 v5 模型证据，仅补充必要的新节奏上下文。force=true 才重新执行原模型推理。status/cancel 只接受 action。

状态为 idle/running/cancelling/completed/cancelled/budget_exhausted，processed 计已结束的条目，逐条 results 区分 already_current/committed/partial/failed；完成批次仍需检查每项结果。取消或预算耗尽保留已完成的原子提交，当前未提交条目不写失败缓存。MCP 断开后任务继续受预算约束，另一连接可取消。启动与提交都验证当前录音，数据库异常回滚特征与自动标签。最多选取 50 秒模型音频和 90 秒节奏上下文，三次重试上界为 420 秒解码选段，均受任务预算与协作取消控制。

不写音频、metadata、手工覆盖、审核反馈、队列或偏好，不上传。新节奏失败不伪造 NON_SPORT；已足够的旧 SPORT 仍可用，其余 MOOD 无结果。完整性 complete 仍表示原模型/声学阶段完整，节奏阶段另看 rhythmState。旧版 V5 到 V6 的迁移规则已停用，现行行为见下文 V7 说明。

`explain_analysis.workout` 新增节奏版本、状态、复用标志、持续强窗与独立支持片段数；`diagnose_analysis` 增加 productionPulse 及其实际源区间，仍不写缓存或标签。当前Rules9固定宽松阈值；旧三档输入不再改变行为。手工优先、标题强制古典、独立 CALMNESS/旧 QUIET 兼容保留。算法、研究来源、限制与验证见 [运动 v8](../../docs/workout-music-v8.md)。

后续[重音/音乐标签受控评估](../../docs/workout-accent-evaluation.md)已记录和光慢主拍正例及未通过的候选。该研究未新增生产特征或模型：MCP仍为Analyzer6/Rules8及相同28工具，没有研究特征导入接口，`analyze_tracks`不会执行musicnn或改写人工反馈。


## 个人标签学习（同步协议3；开发版与 NativeAOT 同为38工具）

新增工具复用客户端服务：

| 工具 | 操作 / 参数 | 边界 |
|---|---|---|
| preference_data | status/list/capture/dimension/import_regression/export/clear（兼容delete）；dimension、path、ownerConfirmed | 首次直接可用，已配对设备自动同步唯一学习数据集；clear仅清除学习数据并传播防复活边界，之后可立即重新标注；回归导入仍须本人/版本确认 |
| preference_profile | 已弃用兼容入口，旧list/dimension/import_regression/export/delete仍工作；create仅接受personal并幂等返回唯一标识，名称忽略；select只接受当前内部标识 | 不创建或切换另一份数据；旧标识和synthetic_validation用途明确拒绝；新调用改用preference_data，无需name/profileId |
| preference_inventory | status/register/freeze | 每次登记最多6首身份；不生成答案；不足不能伪造冻结 |
| preference_batch | status/prepare，可选 dimension | 六首盲标、续接；不显示预测/分数；MCP 不返回封存答案 |
| preference_answer | recordingId、answer、basis、reason≤500、resolve，可选 dimension | 明确人工答案；单维冲突需复核全部头；撤回只失效受影响头 |
| preference_identity | recordingId、work、album、artists、exposed | 跨维共用作品/艺人/专辑分组；身份污染停止评估 |
| preference_training | status/learn/resume/cancel/diagnostics/activate，兼容 prepare/extract/train/evaluate/regression_extract；可选 dimension、downloadConfirmed | 独立CPU worker；单次最多6录音、2 CPU、240秒、总2GiB job；按需公共组件；旧11仅运动回归 |
| preference_conflicts | 可选 dimension | 只读该维训练冲突；不返回封存标签、原话、路径、向量或凭证 |
| checkpoint_client | 无参数 | 使用 QueuePersistence 保存实时队列/手动项、源与锚点、模式、进度并刷新设备本地设置；不暂停、不改音量、不解析待交接源，不写媒体 |

四个 dimension：MOOD SPORT/NON_SPORT，VOICE VOCAL/INSTRUMENTAL，GENRE CLASSICAL/NON_CLASSICAL，CALMNESS CALM/NON_CALM。省略 dimension 使用当前界面维度；旧学习数据仅在schema升级时重置一次，旧协议事件明确拒绝。答题另支持 UNCERTAIN/UNRESOLVED/SKIP/WITHDRAWN，未答不补自动值，AUTO 不属于个人人工答案。basis=whole_recording_familiar/listened_full/excerpts_only/unclear；仅前两种明确二元答案拟合。

四维共享表示缓存和全局隔离角色，监督头、样本计数、分数边界、验证、失效各自独立。个人分数是未校准 margin。MOOD ±.25，VOICE/CALMNESS ±.35，GENRE ±.4；阈值等号弃权。详细材料及各维验收门槛见 [当前协议](../../docs/personal-tag-learning.md)。工程支持每维通过真实独立检查与本机可信部署校验后自动启用；无独立真值时保留公共规则。不能把合成夹具的链路成绩作为用户准确率。

preference_data status 返回每头正负/不确定/冲突、阈值契约、模型元数据和有界同步游标/本地提交时间，不默认给原话/向量。explain_analysis 增加 personalLearning，明确 PUBLIC_AUTO、未启用个人层、手工最终优先及 ClassicalTitles 的 GENRE 自动优先级；旧 QUIET 只为 NON_SPORT，不推导 CALM。

LAN preference_delta 使用版本3、最多100事件/页和独立上传/下载游标。旧 state/exchange 继续兼容 format 2，改为直接领域合并，不写每设备 inbox。标签与模型状态分别同步；手机只标注、同步和看训练状态，不执行桌面 Python 产物。

`preference_batch(action="match")` 每次最多核验六个本机文件、60秒，只按完整内容 SHA-256 建立跨路径绑定，保留缺文件引用与继续核验游标。

## 固定宽松运动识别（Rules9）

Windows / Android 均移除灵敏度选项。生产路径、追加采样、节奏补采及解释统一采用 NORMAL：模型阈值3.25、旧声学规则阈值.60。旧设置LOOSE/STRICT及旧同步输入不会改变有效行为。既有MCP没有可写灵敏度参数，Schema继续拒绝额外`sensitivity`参数，不能藉诊断工具切回较严档。

`explain_analysis` 返回`sensitivity=NORMAL`、`workoutPolicy=fixed_normal`、`rulesVersion=11`、`currentAnalyzerVersion=7`。v7 分析结果使用共享 `clap2-xxs-audio-qint8.onnx`（32kHz、3×10s 主体首轮 + 不确定时主体延展最多 3×10s 形成 3×20s，总预算最多 60 秒，不再执行 30 秒 HPSS 脉冲），`thresholds` 返回四维校准阈值（`VOICE=-0.042`、`MOOD=0.025`、`GENRE=0.025`、`CALMNESS=0.030`），`workout.method` / `calmness.method` 为 `clap2_zero_shot`。只使用与当前文件匹配的 V7 分析结果。启动时自动清理旧版缓存，缺失时按设备现有分析设置重新分析，`pendingReanalysis` 标明待分析状态。`legacyResult` 字段保留供兼容诊断。`diagnose_analysis`、`analyze_tracks` 同步使用 V7。手工覆盖、其他三维、ClassicalTitles及已验证启用的个人结果优先语义不变。详见[固定普通规则](../../docs/workout-fixed-normal.md)。

学习同步页总携带`resetBoundary`和`generation`；无正文页也传播清除。旧协议1/2要求升级。并发清除的边界取并集；未观察到全部清除的写入被清除优先规则舍弃。普通并发答案保留修订冲突。完整一次性重置、普通业务保全及重新使用语义见[学习数据协议](../../docs/personal-tag-learning.md)。

## 主列表自由标注、人工筛选与列控制

`set_smart_tags` 的新明确操作按实际修改维度排入学习，来源`explicit_daily_tag_correction`、依据`track_tag_feedback`，不伪造完整聆听。AUTO撤回日常来源，独立盲标保留；缺文件/身份/表示不阻塞日常保存。`preference_data {"action":"capture"}`处理新本机审核事务和待处理项，每次最多六个完整内容hash，无模型推理。`status.dailyFeedback`报告真实来源、选择偏差和待处理原因，`trainingLabels`对同录音同维去重、排除来源分歧和并发。历史审核及同步回放不变成人工新答案。原材料门槛、候选部署和封存隔离保持；自选候选不代表独立准确率。设置批次变为可选。详见[自由反馈协议](../../docs/manual-tag-learning.md)。

`search_tracks` 可选`onlyManual:true`，与query/folder/artist/album/tags作AND；任一当前有效MANUAL维度命中，最后一维AUTO后移出，自动结果和审核历史不命中。先筛全量再分页，返回total/nextOffset；不改UI筛选偏好。

`song_columns`（第38项）使用当前主窗口列服务，不激活或导航。`status`只读；`set`指定tag与visible/width/order之一，width64–3000 DIPs、order0–10；`save`保存当前布局。tag为Title/Artist/Album/Duration/FileName/Modified/Format/Mood/Voice/Genre/Calmness；Title不可隐藏，旧Tags拒绝。返回实际列、持久化状态、原生表头菜单开闭和勾选诊断。`checkpoint_client`同时保存当前列布局，便于保全重启。开发版和NativeAOT目录均38项、描述/Schema相同。

`get_diagnostics.mainLayout.smartTagColumns.quickCorrection` 增加`menuOpen/currentValueLines/keepsOpenAfterSave/currentValues`；第一列只显示一行当前值，不暴露学习私有答案。当前右键菜单保持打开，事务成功才刷新值和手工勾选，失败可重试，固定原目标快照；业务写入仍经`set_smart_tags`。菜单连续点击、外部/Esc关闭和视觉排版需要最小真实UI验收，不能由诊断字段代替。


### 标签学习编排与可信启用

`preference_training` 保留旧的 `status/prepare/extract/regression_extract/train/evaluate/cancel`；新增 `learn/resume/activate/diagnostics`。`learn/resume` 运行与两端设置相同的四维编排，不要求传维度。首次缺运行材料时返回 `learning.state=download_required`，不会开始网络下载；`downloadConfirmed=true` 表示确认约615 MB公共权重、数GB CPU依赖及至少6 GB磁盘的具体下载。既有已确认版本在中断后保留确认。

`status` 仍保留旧单维 `state/runningDimension`，新增 `learning` 的整次任务状态、running、processed/total/uncovered、部署版本。`preference_data status` 的 `heads` 含 annotatedCount、trainingLabels、正反计数、material 缺项和单维状态，顶层 learning 是普通用户任务。`diagnostics` 返回各维 enabled/version、范围和本地结果计数；不会返回权重/向量/答案理由。`activate` 要求已经由本机正式服务生成的完整检查凭据，随后自动启动全库更新；不能靠同步元数据、传入权重路径或切换合成开关部署。

每工作批次六首/两CPU/240秒/2 GiB Job Object，后台自动续接；整次六小时、全库每轮一万首，崩溃自动恢复最多三次。取消保留完成缓存，失败可重试。学习数据清除移除个人指针、向量与任务产物，普通分析缓存和手工标签保留。`get_track/search_tracks` 的 tagSources 现在也可能为 `PERSONAL`；字段名和 AUTO/MANUAL 语义兼容。`explain_analysis` 增加 publicAutomatic 和个人结果版本，手工/古典标题优先不变。

配对 TLS 协议3提供 `preference_training {action:status|learn|resume|cancel,downloadConfirmed?}` 和只读 `preference_results {offset,version?}`。前者 status 返回同一 PreferenceService 状态；后者每页最多100条，以 generation、激活模型版本、答案头hash、结果快照hash和全文件SHA-256绑定数据型决定。翻页版本变动明确报重试。Android 不执行模型、不接收向量，只有本机准确字节及当前标注/版本匹配时使用 PERSONAL，否则公共规则。后台每次至多六文件/60秒核验，前台自动续接；撤回/清除随修订传播。离线尚未观察到另一端撤回的设备遵循最终同步语义，本机手工修正始终优先。

验证入口：`test-tag-learning-client.py --exe ... --data desktop/artifacts/...fixture --components ... [--real-extract]`，拒绝生产路径和既有夹具目录。它用声明生成的材料模拟独立可信输入，只在隔离库验证训练→固定检查→原子激活→44首全库更新→撤回回退，并与一次真实CLAP提取分开报告。数值夹具和模拟凭据均不是用户模型有效性证据。

Android结果同步每次最多100页并持久化 offset/version；快照变化后从头重新获取，完成后归零。手机界面分开显示电脑更新进度与本机按准确文件签名核对的匹配/回退数量，不以远端元数据宣称本机运行模型。


### LAN 公网加固（传输协议 4）

新增本地文件备份管理后共40个工具。`lan_sync_status` 新增 bindAddress/configuredPort、budgets、activeConnections/unauthenticatedConnections、sourceBuckets、connectionRejected/idleEvictions/authenticationFailures/protocolFailures/rateLimited、recentEvents（最多20条脱敏连接拒绝/异常/空闲驱逐/恢复事件，含stage/reason/op/proxied/sourceKind/active/pending/retryAfterSec/elapsedMs，不含邀请码/token/私钥/原始IP，并同步限流写入 `app.log` 的 `[lan]` 通道）、tasks[].id/deviceId/state、devices[].permissions/credentialPolicy/migration（expiresAt恒null）。个人服务端采用“外紧内松”准入：全局64连接、16未认证（单源8）、32已认证（单源16、单设备12并优先驱逐同设备空闲保活会话）；基于失败的60秒源限速（30次认证/预认证失败触发，合法已认证重连不受误伤，另留600次/分钟洪水阀）；业务/大帧信号量4路并平滑排队最多5秒，取消500ms写冷却，文件/APK读写统一128 MB/s平滑限速。请求间正常EOF与空闲超时不计入 protocolFailures；回环PROXY v2解包前不占127.0.0.1每源额度。安全计数为进程内有界计数。

`lan_sync_control.configure` 仅停止时保存 bindAddress IPv4、port 1–65535，不自动开服务。`invite` 接受 host/advertisedPort/includeQr，成功配对即拥有全部现有同步能力；旧有效设备统一归一为全能力，无需重新配对。`authorize` 和 `invite.permissions` 已废弃且明确拒绝（包括全 true 输入），提示省略 permissions 并用 revoke 移除访问。旧严格布尔参数 Schema 保留以便旧调用得到明确错误；不接受后行为不符。credentialDays 为忽略的兼容输入，凭证长期有效。`capabilities` / `lan_sync_status` 新增 authorizationPolicy=paired_all，六项 permissions 只作兼容读诊断。撤销立即断开连接及取消归属任务，复用 deviceId 的新配对轮换 token。

`lan_sync_control {"action":"firewall_repair"}` 重试同一自动防火墙服务；可能需要合法 UAC，仅提权固定 helper，播放器不常态提权。`lan_sync_status.firewall` 含 state/message、精确 program/port/localAddress/remoteAddress/profiles、ownedRuleCount/activeExactRuleCount、profilePolicy 和 reachability=not_verified。规则仅管理当前用户/数据目录所有者的可核验自建组，随停服/退出/升级路径/端口变化收敛，不碰用户手工规则。回环不用入站规则。非回环来源 Any，支持 LAN 和管理员已有公网 TCP 转发，不自动配置映射。UAC 拒绝、策略禁止、查询/操作失败如实报告；configured 只证明 Windows 规则已激活，不保证第三方防火墙/外网可达。详情见 [部署说明](../../docs/lan-public-deployment.md)。

`checkpoint_client` 现在还调用正常退出共用的 Shell.SaveWindow，保存当前窗口位置/尺寸/最大化、导航目标、目录展开/收起和分隔/歌词布局。显式 JEEKMUSIC_DATA 指向默认数据目录时与省略变量使用同一实例与 MCP 管道，避免同目录双进程；非默认夹具仍保持隔离。

`lan_sync_control cancel_task` 接受 jobId（32 字符，来自 status.tasks），复用 TLS plan_cancel 的业务服务，仅取消该计划；不撤销设备或取消独立学习。tasks.state 区分 running/complete/cancelled/failed。写同步权限在协议4的大帧确认/正文分配之前检查。

### 学习错误合同 v1

`preference_training status` 与 `preference_data status`、设置页和已授权手机共用业务状态。头状态及 `learning` 的 `failure` 包含：`version=1`、稳定 `code`、`stage`（prepare/extract/train/evaluate/update_library/check_material/orchestrate）、可用时的 `workerPhase`、普通用户 `message` / `nextStep`、`retryable`、`dimension`、可空 `exitCode` / `workerErrorType`、可选 `expectedSamples` / `actualSamples`、`historical`、`occurredAt`。没有失败时为 null。旧参数Schema保持兼容；无额外权限或重训动作。

错误码区分 dependency_missing、download_failed、download_integrity、recording_missing、decode_unsupported、decode_length、decode_nonfinite、silent_audio、recording_changed、memory_budget、time_budget、worker_exit、cancelled、interrupted、insufficient_material、validation_failed、check_material_required、local_io、disk_space、work_budget、invalidated、unexpected_failure、history_unavailable。子任务失败跨编排保留，不把执行失败解释为材料不足。高级详情只复制白名单字段，永不包含音频名、标签、文件路径、令牌、原始exception或stderr；Android再次按白名单解析并本地化。

新任务私有目录保留 `diagnostics.json` 的脱敏阶段/退出码，stderr仅留本机有界worker.log（256 Ki字符）；不会上传。本次已证实的历史VOICE失败为 `decode_length` / extract / decode：FFmpeg重采样尾部使10秒输出多103采样，旧程序要求恰好480000而中止。修复用输出端aresample+atrim裁掉多余尾部，不补齐真正短音频；实际失败上下文和原成功上下文均验证前480000采样逐样本相同。历史未保存退出码，返回null。只对失败时间与维度匹配的有界本机任务记录恢复原因；缺记录时明确history_unavailable，不猜测。

不会自动重训。旧worker已成功向量与已验证启用的个人头仅对本次确切解码修订保留兼容，原哈希/验证记录不重写。新候选启用仍执行当前版本和全部独立门槛。


凭证策略更新：已配对token长期有效（credentialPolicy=until_revoked），不执行旧expiresAt，不自动轮换或周期重配；旧token哈希不重置。credentialDays仅保留旧调用兼容且忽略。仍保留手动撤销/重配和降权立即终止会话/归属任务。邀请码仍为5分钟一次性；握手/空闲/6小时会话、计划/暂存资源期限不变。回归验证历史过期字段仍可认证。


### 双向文件与恢复

lan_sync_status.fileSync返回fileProtocol=3、comparison=size+mtime-exact、contentHashing=false、actions/conflicts/deferred、peerConfirmedActions、基线/事务/备份字节及上限。tasks增加kind/reason，区分计划和文件元数据校验/确认/提交任务，保留设备归属。六权限字段保留只读兼容诊断，配对即全能力；旧细粒度修改明确拒绝，凭证仍长期有效。

lan_file_backups（开发与NativeAOT共用）：action=list，offset默认0，每页100；返回receipt/rootId/path/bytes/state/kind、next/hasMore和retainedBytes，无token。action=restore|purge需receipt，且先停LAN服务。restore要求当前路径仍为该事务结果，核对原备份hash并条件提交，保留被替换结果，不推进同步基线。purge仅处理已确认且未变化的单个备份；无递归删除或任意路径参数。文件工作占用时明确拒绝，重试不会绕过预算。这是本机管理员能力，未桥接到TLS端口。

Android直接SAF映射需手机本人选目录；旧映射不可执行，旧文件不搬删。当前双向合同与隔离测试见../../docs/lan-sync.md。

`lan_sync_status` / TLS capabilities 的 `userDataSyncReady` 区分启动期领域合并服务尚未就绪。就绪前 state 返回 transient busy，沿用有界重试，不误报配对授权失败。配对夹具显式等待该诊断状态后检验实际 state 交换。

`lan_sync_status.budgets.deviceAuthenticatedConnections=4` 是单设备已认证连接上限，供文件传输、学习数据、自动轮询及冲突状态独立连接使用；全局已认证连接仍为 16、每来源仍为 8，其他限流保持不变。手机查询目录/预估后立即释放连接，用户数据交换结束后先关闭连接再同步学习数据。`file_revision/file_schedule` 和冲突相关请求遇到 `busy` 与文件请求采用相同的有界重试（间隔 30 秒，最多重试两次）；不自动重试配对或学习启动。工具输入 Schema 不变，新增诊断字段向后兼容。

手机 Wi-Fi 同步策略：TLS `capabilities.syncNetworkPolicy=true` 表示电脑接受 `file_schedule.schedule` 的可选布尔字段 `wifiOnly`、`waitingForWifi`。`lan_sync_status.fileSync.schedules[].schedule` 原样提供最后一次经认证的手机报告；这些字段不是电脑实时观测的手机网络状态，断开 Wi-Fi 时报告可能无法更新。旧手机可以省略，手机连接旧电脑时不发送这两个字段。MCP 工具输入 Schema 不变；电脑不能更改手机本机的 Wi-Fi 选项。开发版和正式版使用同一服务。

同一调度报告的 `state` 可进一步显示 `reading_baseline`（读取已确认记录）、`pc_scan`、`reading_manifest`、`local_recovery`、`phone_scan`、`reconciling`、`waiting_for_background`。正常后台交接不是 `cancelled`，不增加失败退避。手机合并阶段报告并串行发送，避免进度通知自身占满设备连接。字段类型与工具输入 Schema 均不变，旧电脑仍接受这些普通状态字符串；仍以最后一次经认证的报告为准，不把离线时的旧状态当作实时进度。

`lan_sync_status.fileSync.admissionWaitMs=250` 表示已认证文件请求在工作许可被占用时最多短等的毫秒数。工作并发仍为 1，等待受当前认证连接数及请求取消/截止约束；短暂的元数据/调度报告竞争不再立即触发手机的 30 秒 busy 退避。超时继续返回兼容 busy；工具输入 Schema 不变。

手机同步界面的版本大小、预估总大小及传输进度使用当前语言的千分位分隔符显示。MCP 和同步协议中的 `size/bytes` 继续返回原始整数，不转换为带分隔符的字符串；工具描述、参数类型和 Schema 无变化。


`lan_sync_status.fileSync` 的 `metadataObservations/hashBytes/transferBytes/sidecarParseBytes` 为当前进程累积计数；取同步前后差值，无变化对账 hashBytes=0、transferBytes=0。metadataObservations 是文件元数据观察数，不含 SQLite/目录元数据。原版本比较的 hashBytes 保留兼容字段且始终为0，hashPurpose=none；普通扫描、完整传输、条件提交、删除及恢复不依赖内容摘要。自动标签传输只对已经决定传输的文件核对媒体字节，另计 `audioReuse.hashBytes`，不混入扫描计数。证书、凭证或路径字符串的加密/散列不受影响。CUE 缓存未命中/变化解析单独计 sidecarParseBytes。开发与正式AOT共用服务和Schema；工具数量由实际 tools/list 读取，不硬编码。

`lan_sync_status.manifestCache` 返回 PC 元数据清单的 `hits/misses/invalidated/entries/estimatedBytes`、`maximumEntries=16`、`maximumBytes=67108864`、`fallbackMs=900000`。`source=library_scan_and_path_watcher`：健康连续监听下，普通歌曲/旁文件事件只刷新相应路径，曲库扫描共享已经读到的精确大小/mtime；2 秒后到达的曲库扫描通知不再次清空清单。新增进程计数 `incrementalHits`（成功刷新或重新绑定已有清单）、`refreshedPaths`（应用的事件/曲库观察路径数）、`libraryMetadataReused`（无需再次读大小/mtime 的共享路径数）、`fullScans`，以及 `sharedEstimatedBytes/maximumSharedBytes=67108864`。`misses/fullScans` 记录获准开始的完整扫描；错误/被限流请求不计为扫描。目录/链接/仅大小写改名、未知布局、CUE 及其依赖目录变化、监听失效或 15 分钟到期仍完整枚举；增量更新不延长原补查期限。移除授权、停服务或根变化不能复用旧清单。完整根缓存可筛选子目录并保留 CUE 依赖。`budgets.cachedPlansConsumeScanBudget=false`：缓存与增量刷新不占每设备每分钟 4 次的完整扫描预算，其他连接、请求、容量和提交限制不变。TLS plan 可选返回 `cacheHit/scanMs/incremental/refreshedPaths/libraryMetadataReused`；增量刷新使用实际耗时，不一律记为 0。MCP 工具输入 Schema 不变，正式/开发版本一致。详见[PC 本地索引复用](../../docs/sync-pc-file-index.md)。

协商 `capabilities.syncPerformanceDiagnostics=true` 后，手机 `file_schedule` 可选新增布尔 `lastManifestCacheHit`、非负整数 `lastPreparationMs/lastProtocolRequests`，以及整数 `lastFirstTransferMs`（最小 -1）。`lastPreparationMs` 是各已完成映射从启动到首个可比较候选的耗时之和，无候选时为准备总耗时；`lastFirstTransferMs` 是本轮启动到首个收发数据块的毫秒数，-1 表示没有传输；`lastProtocolRequests` 为已完成映射的文件请求尝试数，含任务轮询/重试；缓存命中对应最后一个已完成映射。异常中断前未完成映射的计数可能未计入，不当作完整一轮性能。旧手机可省略，连接旧 PC 时不发送这些字段。MCP 工具描述同步更新，输入 Schema 保持无参数，数字仍为原始整数，无音频路径或凭据。

手机按 PC 元数据页、手机扫描批次处理变化，不等待手机全目录扫描；删除等完整快照，CUE 等音频依赖。曲库刷新在映射完成后按最多 200 路径批量执行，`state=library_refresh`，持久刷新记录全部成功后才清除；取消/失败会重做未确认批次。实际测试与准备边界见[性能验证](../../docs/sync-streaming-performance.md)。

`fileWatch` 报告复用曲库 watcher 的 epoch/events/lastTrigger、2秒合并、30秒轮询和900秒兜底合同。`fileSync.schedules[]` 是通过现有配对认证收到的手机调度报告，带 scope/reportedAt（可陈旧）：trigger、dirty、running、paused、cancelled、foreground、backoffUntil、lastSuccess、nextReconcile（Unix ms，意图时间，受Android系统约束）、watchDirectories/watchFailed、lastMetadataObservations/lastHashBytes/lastTransferBytes。报告不代表Windows主动连接或唤醒手机；没有新的远程MCP桥。映射暂停和取消语义、时间精度映射、旧基线迁移及局限见[同步合同](../../docs/lan-sync.md)。

Windows `lan_sync_status` 工具描述同步说明以上手机策略；输入 Schema 和工具参数不变。既有手机调度报告的 `state=checking` 表示轻量预检（`running=false`），`transferring` 表示进入文件动作。`nextReconcile=0` 表示没有定期手机全量补查，`watchDirectories=0` 在新策略下是正常状态。现有 `lastLocalIndexHits/Misses` 等计数仍描述上次完成的对账，不能把未启动的预检算成新同步。开发版、正式版共用实现。 [Phone change detection and manual refresh](../../docs/sync-event-driven.md).

### 文件同步协议3：仅大小和修改时间

最新客户端增加独立能力 `capabilities.fileComparisonPolicy=mtime_then_size_then_last_edit`，物理版本合同仍是文件协议 3 / `m2:size:modifiedNs`，无需重配。两端都存在时先比较实际文件 mtime，较新者胜；相同 mtime 与大小视为一致，不读内容、不查软件时间；只有相同 mtime 且大小不同才通过已有 `file_probe` 读取 `editedAtMs` 并比较。缺失为 0，相同记录无法判定时产生 `same_time_different_size` 冲突。已确认且未再变化的时间舍入落地对保持稳定；删除、未知/离线仍按基线处理。旧客户端没有协商该能力时保持旧比较方式。

`file_probe/file_verify` 的 `editedAtMs` 是可选非负 Int64 Unix 毫秒值；上传 `file_begin` 可带同名可选整数，负数/错误类型拒绝。下载与上传保存来源端的时间，不用本机接收时间替代。常规 manifest/手机扫描不增加逐文件时间记录查询，未变化轮次不读取音频内容。

`lan_sync_status.fileSync.fileComparisonPolicy` 显示当前支持的策略；`fileSync.lastFileEditTime` 与 `get_diagnostics.tagWriting.lastFileEditTime` 返回 `policy/history=false/unit=unix_milliseconds/problem`。本机歌词/封面成功写入后只覆盖该文件的最后一个时间，绑定当时 size/mtime；不保留编辑操作历史。问题码 `last_edit_time_unavailable` 表示记录存取失败，没有原始路径/内容/凭据。MCP 工具描述同步更新，工具参数 Schema 不变，开发与正式版使用同一业务实现。具体行为及验证见[最后编辑时间规则](../../docs/sync-last-edit-time.md)。

`lan_sync_status.fileSync.expiredUploadPolicy=fresh_admission_restart` 表示过期或已中止的上传在重新 `file_begin` 时按新上传准入；`restartedUploads` 是当前进程成功重新准入的次数。相同操作号必须匹配原路径、源版本和提交前提，重新检查基线、权限、并发、空间及每日上传预算，成功后从偏移 0 开始，可选返回 `restarted=true`。重用原事务行不再次占用事务行数配额；仍存活的可信断点继续续传。prepared/committed/acknowledged 事务保持原恢复或幂等路径，不重置；无法确认归属的私有部分文件保留并拒绝覆盖。对 expired/aborted/conflict 的 `file_chunk` 明确返回 `upload_restart_required`，不再返回可能误当作成功的偏移 0。旧手机调用兼容，无新增 MCP 参数，工具输入 Schema 不变，开发版与正式版共用实现。原因及验收见[过期上传恢复](../../docs/sync-expired-upload-recovery.md)。

`lan_sync_status.fileSync.metadataDelta` 新增 protocol=1、policy=confirmed_snapshot_delta、history=false 和进程内 rounds/fullRounds/rowsSent。最新手机完成首次状态建立后只获取变化的文件信息与基线，包括删除及最后软件编辑时间变化，无变化返回 0 个路径；未确认/丢失的缓存才重新获取全量。手机复用本地文件索引，不传输未变化文件的信息。协商 `capabilities.fileDeltaProtocol=1` 后，手机调度可报告非负整数 lastMetadataRows 与布尔 lastIncremental，含义及 reportedAt 边界见[增量文件信息](../../docs/sync-incremental-metadata.md)。工具描述同步更新，MCP 输入 Schema 不变。

`capabilities.localFileIndex=1` 允许手机调度报告非负整数 `lastLocalIndexHits/lastLocalIndexMisses`（已完成映射的本地索引命中/完整枚举数）、`lastLocalIndexRefreshedFiles`（按事件重新观察的路径数）及 `lastLibraryMetadataReusedFiles`（复用日常曲库扫描精确描述符信息的路径数）。这些值属于最后完成轮次，可能陈旧，以 `reportedAt` 为准，不返回路径。完整索引由目录监听维护，包含歌曲、歌词、封面和 CUE；MediaStore 歌曲列表不作为缺失或删除依据。监听连续可靠时，无变化轮次不重列目录或逐文件 stat；目录结构变化、监听中断/失败、进程重启和 15 分钟补查重新枚举。传输及条件提交仍实时检查目标版本。旧 PC 自动去掉新增报告字段，MCP 输入 Schema 不变，正式与开发实现一致。见[手机本地索引复用](../../docs/sync-local-file-index.md)。

`capabilities.fileAudioReuse=1` 表示支持自动标签传输。`fileSync.audioReuse` 返回 protocol=1、policy=changed_files_only_exact_media_sha256、formats、unsupported=full_file、scanReadsAudio=false，以及 PC 进程内 hashBytes/reusedBytes/copies。媒体 SHA256 只在变化文件的传输优化中计算；确认字节一致后传送其余容器/元数据字节，并复用接收端现有媒体范围重建完整源文件。格式未知/不明确、小文件、媒体不一致或旧客户端均沿完整传输。PC reusedBytes/copies 是本机上传暂存复用计数；手机认证调度 lastAudioReusedBytes/lastAudioReusedFiles 汇总该轮双向复用，依然可能陈旧，以 reportedAt 为准。参数 Schema 不变，正式与开发共用实现。协议、恢复边界和验证见[自动标签传输](../../docs/sync-audio-reuse.md)。

两端必须同时升级。文件版本用 `stamp=m2:size:modifiedNs` 表示，取代内容 hash；基线 comparisonProtocol=2 和已保存的两端落地时间对应关系保留，不清空基线。相同大小和精确修改时间即视为同一版本，即使内容不同。续传校验事务归属、文件身份和已持久化的部分文件大小/修改时间；无法确认的部分文件不覆盖用户文件。旧事务仅能从现存元数据迁移，无可靠元数据时保留并报告延期。认证、TLS、路径边界、撤销和配额不变。MCP 参数 Schema 无变化，新增诊断值两种构建一致。

## 演唱语言过滤

2026-11-08 根据用户确认，替换此前按歌名字符判断的实现。`CHINESE` / `NON_CHINESE`、`ENGLISH` / `NON_ENGLISH` 令牌保留，但语义改为**实际演唱语言**，不再检查标题、文件名、艺术家或歌词。现有选择沿用并应用新语义；此前字符过滤结果不能当作语种结果。

- 中文为已确认包含 zh/yue 的人声语种，英文为包含 en；混合演唱可同时为中文和英文。非中文 / 非英文只在语种已知时表示不包含对应语种。未知、未识别、文件签名过期及纯音乐均不匹配任何一项，尤其不把未知归入“非”。
- 各组内部互斥，跨组和四维智能标签、标注状态、来源、搜索取 AND；列表、目录/艺术家计数和后续列表队列共用管线。`tags` 上限 6；`song_filter` 省略 tags 保持选择，`tags=[]` 清除；搜索不保存界面筛选。
- 语种的手工纠正是独立数据，不改变原有四维 MANUAL/unannotated 的含义，也不生成学习答案。不修改或嵌入媒体标签。
- 配对 LAN 元数据支持可选 `state.vocal_languages` v1 扩展，自动结果和手工覆盖分别按时间合并，“恢复自动”保留清除记录，避免旧覆盖复活；普通元数据轮询不需要打开分析向量交换。接收时必须匹配文件大小、时长（容差 1 秒）和 CUE 起点，保存为本机当前文件签名。仅元数据匹配并非内容相等证明；沿用现有文件同步策略，不计算媒体内容哈希。不通过旧目录兼容适配器交换语种，也不交换本机筛选偏好。旧版忽略可选扩展，两端升级后才完整交换。
- `singing_language status.pairedSync` 报告版本、传输方式、来源和清除/匹配策略。现有工具、参数 Schema 和 43 项目录不变；开发版和 NativeAOT 均提供完整实现。

### singing_language

开发版、日常版和正式 NativeAOT 完整提供同一个工具，目前共 **43 项工具**。

| action | 参数及行为 |
| --- | --- |
| status | 可选 trackIds 和 offset/limit。返回模型、任务进度、失败数、当前曲目及近期 20 项结果；tracks 分页返回每首语言及来源、置信参考值和取样证据。|
| prepare | 首次需 downloadConfirmed=true；下载并校验多语种 Whisper tiny GGML 模型（77,691,713 字节，约 78 MB）。不分析歌曲。|
| start | 必填 scope=library/current_list/track_ids，track_ids 另需 trackIds；其余 scope 拒绝 trackIds。当前列表必须已计算完成且非空，捕获后切换视图不改变目标。首次缺少模型需 downloadConfirmed=true；默认只处理没有有效结果的歌曲，force=true 重做自动证据并保留手工覆盖。|
| cancel | 仅 action；协作取消，保留已完成结果，不回滚。|
| set | trackIds（1–1000）和 value=CHINESE/ENGLISH/CHINESE_ENGLISH/OTHER/INSTRUMENTAL/UNKNOWN/AUTO。一次校验并原子保存手工覆盖；AUTO 删除该手工覆盖，恢复有效自动结果，没有自动结果则回到未识别。|

任务 state：idle/preparing/running/cancelling/paused/completed/completed_with_errors/cancelled/failed。`failed`、`error`、`errorDetail` 及 `recentResults` 用于定位部分失败；界面也显示失败数量。`get_diagnostics.singingLanguages` 复用同一状态；`songFilter.singingLanguagePolicy` 说明新策略，旧 `titleTextPolicy` 已移除。`get_track` / 搜索 / 列表输出增加 singingLanguage。missing 为 null，其余 state 为 known/unknown/instrumental，source 为 AUTO/MANUAL。

`libraryCoverage` 独立报告全曲库的 `totalTracks/validCachedTracks/pendingTracks`，以及有效结果中的 `knownTracks/unknownTracks/instrumentalTracks/manualTracks/automaticTracks`；不受 trackIds 或分页影响。unknown 和 instrumental 是已保存结果，计入有效缓存；仅有恢复自动的墓碑或签名过期的记录仍待识别。`total/processed/failed` 是当前进程中的任务进度，idle 或 processed=0 不能证明全库完成。`resumesAfterRestart` 在 PC 自动分析启用时为 true：启动后从已提交结果重建缺失队列，任务进度计数不跨进程恢复；分析模式为 Manual 时为 false。重新 start 默认只处理缺失有效结果的歌曲。上述字段同样由 get_diagnostics 提供；参数 Schema 和工具数量不变。

普通更新和 `rescan_library full=true` 重建均保留未变化录音的 ID、自动/手工语种与恢复自动墓碑，不再用替换父记录或清空曲库的方式触发级联删除。全量重建仍重新解析所有文件；录音签名变化仍使旧证据失效，真实删除仍清理记录。已被旧版删除的结果无法由此修复重建。

```json
{"action":"start","scope":"library","downloadConfirmed":true}
```

```json
{"action":"set","trackIds":[12],"value":"CHINESE_ENGLISH"}
```

```json
{"action":"set","tags":["CHINESE","NON_ENGLISH"],"annotation":"all"}
```

### 本地识别范围与限制

[Whisper.net 1.9.1](https://github.com/sandrohanea/whisper.net/tree/1.9.1) 和其 NoAvx CPU 原生库随包提供，日常及正式包均保持相同目录布局；模型来自 [ggerganov/whisper.cpp](https://huggingface.co/ggerganov/whisper.cpp/blob/main/ggml-tiny.bin)，固定 SHA256 `be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21`，安装在数据目录 models/singing-language。下载采用临时文件及完整性验证；无音频上传。

每首逻辑歌曲（包括 CUE）最多取三个不重叠的 20 秒片段，2 个 CPU 线程，120 秒单曲协作预算。用现有 mpv PCM 解码及 YAMNet 人声支持门槛后，执行不限制候选语言的音频识别，再检查转写的人声/字符支持。语言分数至少 .6，须两个片段支持同种语言，或一个片段达到 .9；证据不足保留 unknown。分数是模型参考值，未校准为歌唱语种正确率；老录音、重伴奏、方言、短人声及混合语种可能无法识别或误判。仅采样，不能保证发现全曲所有语种。原始转写不保存，手工纠正优先。纯音乐也不得依赖语种检测器的任意输出（[whisper.cpp 对非语音的说明](https://github.com/ggml-org/whisper.cpp/tree/master/examples/cli)）。

右键所选歌曲可重新识别（force）或手工设置；筛选菜单的全曲库识别可继续处理未完成歌曲。文件修改时间、大小及 CUE 范围/时长变化会使旧自动和手工语种记录失效。删除歌曲级联移除记录。


### PC 演唱语言自动分析

PC 演唱语言识别随启动、曲库变化、电源/前台程序变化、睡眠恢复及任务结束自动调度，沿用设置中的分析模式：PluggedIn 仅接通电源，Always 随时，Manual 仅手动；全屏程序运行时暂停自动任务。初次需要模型时自动下载并校验约 78 MB 的 Whisper tiny，音频仍完全留在本机。显式 MCP prepare/start 的 downloadConfirmed 约束保持兼容。Android 仍手动识别，并接受已有配对元数据同步。

自动队列仅处理当前签名缺少有效结果且曲库路径可用的歌曲。unknown、instrumental 和手工结果均算已完成；导入结果或修正先于提交到达时跳过已有结果。单曲失败不阻断其余歌曲，同一签名等待 300 秒再自动重试，模型准备/任务失败也退避 300 秒；版本变化可立即重新排队。每首结果立即保存，重启后重建队列继续补齐，无需再次点击。手动 force 重新识别仍保留手工覆盖。

singing_language status 和 get_diagnostics.singingLanguages 兼容新增 automation：enabled、analysisMode、reason（not_started/manual_mode/fullscreen/battery/ready/running/manual_task/cancelled_by_user/retry_wait/complete/offline）、active、suppressedUntilRestart、modelDownload、retrySeconds、nextRetryAt（Unix 毫秒或 null）、restartPolicy。cancel 会停止当前识别并在本进程内阻止自动重启；显式 start/prepare 或下次重启解除该暂停。分析条件暂停不设置此标记，条件恢复自动继续。没有后台轮询完整曲库，完成后仅等待相关事件；退避期间仅设一个到期计时器。工具数量、动作枚举和参数 Schema 不变，开发版和 NativeAOT 共用服务与调度器。


### 语言元数据交换诊断

lan_sync_status.metadataSync 独立于文件同步和 lastOperation，按已配对设备报告当前 PC 监听进程的元数据交换：requests、responsesSent、failedRequests、lastRequestAt、lastResponseAt、peerAppVersion、peerHasLanguageExtension、peerExportedLanguageTracks、lastSentLanguageTracks、lastErrorType。时间为 Unix 毫秒；版本号仅保留至多 64 个 ASCII 版本字符。不保存歌曲引用、路径、凭据或交换正文，不写入用户配置，重启计数清零。failedRequests 是已鉴权 state 请求进入处理后的格式校验或服务失败，不含连接正常关闭和鉴权前失败。

responsesSent 表示已完成 TLS 响应写入，不能代替 Android 已导入、签名匹配或界面显示的确认。peerExportedLanguageTracks 是手机在下一次请求中实际导出的当前签名记录数，可能包含恢复自动墓碑；不是电脑对手机导入成功数的推测。无 state 请求时 devices 为空，不能从文件同步完成或 protocolFailures 推断语言交换是否成功。输入参数 Schema 和工具数量保持不变，两种 Windows 发布方式均完整提供。


Android 语言结果显示与后台交换：新版本后台同步在文件检查后额外执行元数据交换，文件检查点未变化也执行；不重读音频、不运行识别或标签学习。遵守现有配对、同步开关、网络策略、取消和 Android 后台调度。手机筛选面板根据当前签名的实际缓存显示覆盖率，明确语种/纯音乐/未知计数与本机任务进度分开。可用 metadataSync 的请求、下发和下一轮手机导出数量辅助诊断，仍须以手机导入日志或缓存状态确认落库。

## 文件夹封面

`folder_cover` 与左侧文件夹树、列表页头和歌曲菜单共用封面服务。使用 `list_folders` 的 `id` 作为 `folderId`，或使用 `search_tracks` 的 `folderId` 和新增返回字段 `dir`。省略 `dir` 或传空字符串表示根目录，子目录使用相对路径，支持正斜杠和反斜杠。仅适用于可用的曲库目录，不含临时打开的目录。

- `{"action":"status","folderId":1}` 查询根目录的选择和显示状态。
- `{"action":"set","folderId":1,"dir":"Rock/Live","trackId":42}` 选择本目录或其子目录中的歌曲。没有封面或不属于该目录时保留原选择。
- `{"action":"set","folderId":1,"imagePath":"D:/Pictures/cover.jpg"}` 导入本地 JPEG、PNG 或 WebP，最大 20 MiB。只保留缩略图，源图移动后仍可使用。仅 set 操作接受且必须指定 `trackId` 或 `imagePath` 之一。
- `{"action":"reset","folderId":1}` 清除根目录手动选择，恢复自动。

结果包括 `mode`（`auto`、`track`、`image`）、`automatic`、指定的 `selectedTrackId`、实际使用的 `effectiveTrackId` 和 `hasCover`。没有对应歌曲时 ID 为空。自动模式优先使用当前目录的歌曲，再按子目录顺序查找，同专辑共用封面。指定的歌曲不可用时保留选择并优先使用同步缩略图，缺失时暂用自动封面，无图时（包括空目录）返回 `hasCover: false`，文件夹树和列表页头显示与歌曲相同的默认唱片封面，颜色由文件夹名决定。结果另含 `folderCoverProtocol: 1` 和 `waitingForTrack`（指定歌曲尚未出现在本机）。本机按卷和目录保存，不修改歌曲文件。

`sync_mesh status` 返回 `folderCoverProtocol: 1`。使用平时的同步入口，或通过 `sync_mesh sync` 触发已启用的 PC 对端同步。Android 仍由手机发起连接。手选图片、歌曲及恢复自动随 Mesh 用户数据双向合并，只在映射集合中按相对目录应用。图片路径仅用于 Windows 本机导入。手机自动模式可按目录获取电脑实际显示的歌曲缩略图。兼容性和选择范围见[网状同步](../../docs/mesh-sync.md)。

## 艺术家封面

`artist_cover` 与艺术家列表的头像按钮、歌曲菜单的“设为艺术家封面”共用封面服务。固定到导航栏的艺术家与艺术家列表、详情页同步显示相同的头像，无可用封面时显示首字。传入 `search_tracks` 返回的 `artistKeys` 中的一个值作为 `artistKey`，未知艺术家用空字符串。选择和恢复自动选择都会随同步网络的用户数据交换，不额外下载图片或修改音乐文件。

- `{"action":"status","artistKey":"echo lane"}` 查询选择和当前显示的封面。
- `{"action":"set","trackId":42}` 直接使用这首歌的封面。歌曲只有一位艺术家时可省略 `artistKey`，合唱歌曲必须指定其中一位。没有封面或艺术家不匹配时保留原选择。
- `{"action":"set","artistKey":"echo lane","trackId":42}` 指定该艺术家名下有封面的歌曲。可用 `search_tracks` 按 `artistKey` 查询歌曲 ID。同专辑歌曲共用封面。
- `{"action":"reset","artistKey":"echo lane"}` 恢复自动选择。只有 set 接受且必须提供正整数 `trackId`。

返回 `automatic`、用户指定的 `selectedTrackId` 和实际显示的 `effectiveTrackId`。指定歌曲暂时不可用时保留偏好并尝试其他歌曲，找不到对应歌曲时相应 ID 为空。没有可用封面时界面显示首字。

`artist_cover` 和 `sync_mesh` 的结果包含 `artistCoverProtocol: 1`。前者的 `waitingForTrack` 表示已指定歌曲，但当前艺术家名下还没有匹配的本地歌曲。原有显式传入 `artistKey` 的调用仍然有效。可调用 `sync_mesh` 的 `sync` 操作触发与启用同步的电脑交换，Android 在同步轮次中拉取和推送。

用 `sync_mesh` 的 `status` 查询本地同步存储用量。输入参数和权限保持不变。返回的 `storage` 按 SQLite 中同步表的键、类型和值的 UTF-8 字节数统计，不含索引、数据库空闲页和日志。

- `rows`、`bytes` 为全部同步记录的行数和字节数。旧字段 `maxRows`、`maxBytes` 现在均返回 JSON `null`，表示取消全局上限。调用方应在计算占用率前判断上限是否为空。
- `cacheBytes` 仅统计可重新生成的分析和自动演唱语言同步记录。用它和 `cacheSoftLimitBytes` 比较。Windows 默认为 1 GiB，Android 为 512 MiB。变更检测摘要、版本信息和待应用标记计入总量，不占缓存预算。手动语言选择及恢复自动的记录始终保留。
- `cacheProjection=sha256` 表示按摘要比较缓存。`cacheEvictions` 是因超过软上限而清理的累计条数，`cacheWritesPaused` 表示当前磁盘可用空间低于 256 MiB，`cacheWriteRetries` 记录本次启动后因存储写入出错而跳过缓存重试的次数。
- `analyzerVersion` 为当前分析版本。启动时清理旧分析记录、已迁移的旧同步组副本和快照。过期分析不再写回。诊断旧设备的同步失败时，仍可检查 `lan_sync_status.recentEvents` 中的操作和错误码。

每位艺术家的选择独立合并，冲突沿用同步网络的混合逻辑时钟。选择使用音乐集合标识和相对路径（含 CUE 分轨号），各设备的曲库 ID 和本地路径不会随选择传送。尚未映射的本机歌曲在建立映射后参与同步。接收设备暂时没有歌曲时保留选择，待映射和扫描完成后生效。恢复自动选择会同步清除手动指定，各端按可用封面自行选择。旧版设备跳过封面记录，升级后补收。

## 编辑文件标签

Windows 右键单首歌曲或 Android 歌曲更多菜单中的“编辑文件标签”会直接写入本地音频文件。Windows MCP 工具 `edit_file_tags` 与界面共用保存流程。下例会清空流派并更新指定的其他字段。

```json
{"trackId":123,"title":"海岸线","artist":"安然","albumArtist":"安然","year":2025,"discNo":1,"trackNo":7,"genre":""}
```

- `title`、`artist`、`album`、`albumArtist`、`genre` 为单行文本，最多 4096 个字符。空字符串清空。`year` 为 1000–9999，`trackNo`、`discNo` 为 1–65535，传 `null` 清空。省略字段保留原值。`genre` 指音乐文件流派，智能标签仍由 `set_smart_tags` 管理。
- 返回刷新后的歌曲对象。`get_track` 新增 `titleTag`、`artistTag`（不含文件名推断）、`albumArtist`、`fileTagsSupported`（仅表示曲库身份和扩展名符合条件）。清空后展示名称可能回退到文件名。
- 两端支持 MP3、FLAC、Ogg Vorbis、Opus 和 M4A，Android 还支持曲库中的 MP4 音频。临时歌曲、CUE 分轨、播放器占用、无写权限或无法安全保留原有内容时不写入。Windows 沿用 256 MiB 上限，可从 `get_diagnostics.tagWriting` 查看最近写入结果。Android 需要本地曲库文件夹写权限和“所有文件访问权限”。修改后仍按原文件时间排序，局域网同步使用现有的最后编辑时间。
