# 对等网状同步（Mesh Sync）

JeekMusic 采用参考 Syncthing 的**无中心对等网状同步**模型：

- **无同步组、无主 PC / 协调者概念**：所有接入同步网络的机器默认就是同一套个人数据（播放列表、手工标签、歌词偏移、规则、导航、演唱语言、分析缓存与个人学习数据）与共享曲库网络。
- **接入任意一台即获全网授权**：只要新设备通过一次性邀请码配对网络中的任意一台 PC，即自动获得同一网络密钥与全网设备目录（证书指纹、LAN/外网端点与撤销墓碑），从而具备直连网络中其他所有设备的授权与连接能力，即使当初配对的那台中间设备离线也可直连。
- **按设备自由选择同步开关**：每台设备本地对每个已知对端维护独立的 `syncEnabled` 开关：
  - 直接扫码/邀请码配对的对端默认开启同步（`syncEnabled = true`）；
  - 经网状网络自动引入并授权的其他设备默认 `syncEnabled = false`（显示来源如“经由 HomePC 自动授权”），用户可随时一键开启或关闭与任意设备的同步，无需再次扫码。

## 核心协议

1. **网状密钥与自动授权（`meshAuthProtocol = 1`）**
   - 每个网络维护 256-bit `meshKey`（Windows 端使用 DPAPI 加密落盘，Android 端存于应用私有存储，永不进入普通同步载荷、日志或 MCP 输出）。
   - 配对（`pair`）在 TLS 证书钉扎与一次性邀请码验证后下发 `meshId`、`meshKey` 及已知设备目录 `meshDirectory` / 撤销表 `meshRevoked`。
   - 当设备首次直连一台通过网状引入、尚未持有 per-peer `token` 的对端 PC 时，在 TLS 证书钉扎连接上自动透明完成 `mesh_challenge` → `mesh_auth`（HMAC-SHA256 挑战-响应，不依赖设备时钟同步），自动签发并持久化标准 Protocol 4 `token`，随后复用既有认证与限流通道。
   - 撤销某台设备时记录撤销时间戳墓碑并通过 `mesh_gossip` 扩散至全网，各节点收到后自动吊销其 token 并拒绝其后续 `mesh_auth`。

2. **对等 CRDT 个人数据同步（`meshSyncProtocol = 1`）**
   - Windows `MeshJournal` 与 Android `MeshReplica` 共用现有 `sync_group_row` SQLite 表，自动从历史同步组（`meta/active`）无损迁移（保留原 HLC 时间戳与墓碑）。
   - 每个数据键仅保存当前胜出寄存器（或墓碑），按本机单调递增的 `localSeq` 索引；任意两台对端通过 `mesh_pull` / `mesh_push` 交换增量，按 `(physicalMs, logicalCounter, originDeviceId, deviceIncarnation, originSequence)` 确定性合并。
   - 只有远端版本严格胜出时才写入并分配新 `localSeq`，天然避免三角形/网状环路风暴，无需全局协调者、日志压缩或手动检查点恢复；节点清空重装（新 `incarnation`）后对端自动重置其 `PeerCursor` 补齐状态。

3. **对等曲库文件同步**
   - 每台 PC 开启局域网服务后自动共享所有已登记音乐文件夹，并公布稳定 `collectionId`（默认等于 `rootId`，绑定至对端共享目录后自动统一为共享 `collectionId` 并无损迁移曲目引用）。
   - 同一本机目录允许分别关联到共享同一 `collectionId` 的多台已开启同步的对端 PC，每条链路保持独立基线、游标与串行条件提交。
