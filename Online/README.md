# MServer.Online

正式联网的 TCP 控制入口和 KCP 世界入口。运行时为 .NET 10，数据保存在独立的 MySQL 8.4 数据库 mserver_online。旧 MServer 继续作为测试基线。

## 本机启动

1. 在本机 MySQL 8.4 上用迁移账号执行 sql/001_initial.sql。为服务启动准备仅可访问 mserver_online 的读写账号。
2. 配置 MSERVER_ONLINE_DB 为连接字符串，MSERVER_ONLINE_TLS_CERT 为含私钥的本地 PFX 路径。按需设置 MSERVER_ONLINE_TLS_PASSWORD 和 MSERVER_ONLINE_TCP_PORT。客户端必须信任证书并使用证书对应的主机名。
3. 在 MServer 根目录运行 `dotnet run --project Online/MServer.Online.csproj`。默认 TCP 监听 127.0.0.1:33333，KCP 监听 127.0.0.1:33334/UDP。可用 MSERVER_ONLINE_KCP_PORT 修改世界端口。服务启动时检查数据库版本。

动作试点使用 `MSERVER_ONLINE_WORLD_MODE=action-pilot`，同时将 `MSERVER_ONLINE_ACTION_DATA` 指向含 `world-actions-v1.json` 和 `world-actions-manifest.json` 的发布目录。本机联调可直接指向 Unity 工程的 `Assets/Configs/Online`。启动时校验版本、哈希和动作配置。匹配的 NetworkActionDemo 客户端需添加 `-online-world-action-pilot` 参数。

默认 `legacy` 继续使用地图版本 1。动作试点使用地图版本 2，取票和 KCP 入场均校验动作数据版本及哈希。同一进程只提供一种模式。

首段战斗试点使用 `MSERVER_ONLINE_WORLD_MODE=combat-pilot`，将 `MSERVER_ONLINE_ACTION_DATA` 指向 Unity 工程的 `Assets/Configs/Online/Combat` 或同一批发布文件的目录。客户端启动 NetworkActionDemo 时添加 `-online-world-combat-pilot`。两端继续使用工作台已有资产和动作包校验，战斗包的 schema 为 2。旧模式与 schema 1 走路试点入口仍可用。
4. 停止服务后可用同一本地数据库重启，已提交的角色和培养数据继续可读。

## 协议走读

- 入口在 Program.cs。复用旧 GamePackageFilter 处理 TCP 消息边界。
- Network/ControlGateway.cs 先处理 HELLO(version=1)，再处理注册、登录、角色列表和培养。请求按连接串行，响应沿用相同 MsgId 并原样回显非零 Sequence。消息号和类型以 Protos/online_v1.proto 为准。
- 注册只建账号，登录确保玩家档案与首发角色。登录凭据采用带盐 PBKDF2-SHA256。登录后身份绑定至当前 TLS 连接，每个玩家一个活动连接。断开后重新登录。
- 培养由 Data/PlayerStore.cs 在同一个事务内验证角色归属、更新经验、扣除额度并记录操作 ID。重试同一个操作 ID 会收到第一次的回执。
- 登录后通过 TCP GetWorldTicket 取一次性票据。重新签发会替换前一张，票据 30 秒过期。客户端完成场景加载后，以 KCP 可靠消息 JoinWorld 申请进场。KCP 连接须在 5 秒内使用票据。JoinWorld 响应回显请求的封包 Sequence。
- World/WorldHost.cs 独立处理 KCP 与世界循环。入场、生成和离场走可靠消息，MoveInput 与 WorldSnapshot 走不可靠消息。KCP 消息复用 TCP 的 10 字节小端头部，每条消息正好一帧。推送的封包 Sequence 为 0，模拟次序使用消息内的 Tick。角色列表只由可靠消息增删，快照只更新已有实体。
- World/WorldSimulation.cs 以 20 Hz 推进单张地图，最多 8 名玩家，移动速度 5 单位/秒，XZ 各限制在 ±25。玩家定期发递增的输入序号，方向在 250 ms 未更新后归零。快照返回每个实体最后处理的输入序号。位姿随世界会话释放，重进回出生点。
- KCP 单独掉线会发离场事件，TCP 仍在线时可重新取票。TCP 关闭会撤销票据，世界循环清理该连接的实体。KCP 仅监听环回地址，当前用于本机开发。
- 服务端和客户端使用相同 kcp2k 源码修订及 1200 字节 MTU。第三方来源和许可证见 ThirdParty/kcp2k/UPSTREAM.md。
