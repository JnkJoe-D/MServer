using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using GameServer.Network;
using MServer.Online;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using SuperSocket;
using SuperSocket.Server;
using SuperSocket.Server.Abstractions;
using SuperSocket.Server.Abstractions.Host;
using SuperSocket.Server.Host;

var connectionString = Required("MSERVER_ONLINE_DB");
var db = new MySqlConnectionStringBuilder(connectionString);
if (db.Database != "mserver_online")
    throw new InvalidOperationException("正式联调只允许使用独立的 mserver_online 数据库。");

var certificatePath = Required("MSERVER_ONLINE_TLS_CERT");
var certificatePassword = Environment.GetEnvironmentVariable("MSERVER_ONLINE_TLS_PASSWORD");
using (var cert = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, certificatePassword))
{
    if (!cert.HasPrivateKey)
        throw new InvalidOperationException("TLS 证书必须包含私钥。");
}

var portSetting = Environment.GetEnvironmentVariable("MSERVER_ONLINE_TCP_PORT");
var port = 33333;
if (portSetting != null && (!int.TryParse(portSetting, out port) || port is < 1 or > 65535))
    throw new InvalidOperationException("MSERVER_ONLINE_TCP_PORT 必须是有效端口。");

var udpPortSetting = Environment.GetEnvironmentVariable("MSERVER_ONLINE_KCP_PORT");
ushort udpPort = 33334;
if (udpPortSetting != null && (!ushort.TryParse(udpPortSetting, out udpPort) || udpPort == 0))
    throw new InvalidOperationException("MSERVER_ONLINE_KCP_PORT 必须是有效端口。");

var worldMode = Environment.GetEnvironmentVariable("MSERVER_ONLINE_WORLD_MODE") ?? "legacy";
var worldActions = worldMode switch
{
    "legacy" or "party-world" => null,
    "action-pilot" => WorldMapCatalog.FromSingle(WorldActionCatalog.Load(Required("MSERVER_ONLINE_ACTION_DATA"))),
    "combat-pilot" => WorldMapCatalog.FromSingle(WorldActionCatalog.Load(Required("MSERVER_ONLINE_ACTION_DATA"), includeCombat: true)),
    "character-pilot" => WorldMapCatalog.Load(Required("MSERVER_ONLINE_ACTION_DATA")),
    _ => throw new InvalidOperationException("MSERVER_ONLINE_WORLD_MODE 必须为 legacy、action-pilot、combat-pilot 、character-pilot 或 party-world。")
};
var partyActions = worldMode == "party-world" ? PartyActionCatalog.Load(Required("MSERVER_ONLINE_ACTION_DATA")) : null;
var world = new WorldSettings(udpPort, worldActions, partyActions);
if (partyActions != null && Environment.GetEnvironmentVariable("MSERVER_ONLINE_PLAYER_MAX_SPEED") is { } speedSetting)
{
    if (!double.TryParse(speedSetting, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double speed) || !double.IsFinite(speed) || speed <= 0)
        throw new InvalidOperationException("MSERVER_ONLINE_PLAYER_MAX_SPEED 必须是正的有限值（米/秒）。");
    world = world with { PartyPlayerMaxSpeed = speed };
}

var store = new PlayerStore(db.ConnectionString);
await store.CheckSchemaAsync();

using var host = SuperSocketHostBuilder.Create<GamePackage, GamePackageFilter>()
    .ConfigureServices((_, services) =>
    {
        services.AddSingleton(store);
        services.AddSingleton<ControlSessions>();
        services.AddSingleton<ControlGateway>();
        services.AddSingleton(world);
        services.AddHostedService<WorldHost>();
    })
    .UsePackageHandler(async (session, packet) =>
    {
        var gateway = session.Server.ServiceProvider.GetRequiredService<ControlGateway>();
        await gateway.HandleAsync(session, packet);
    })
    .UseSessionHandler(
        onConnected: session =>
        {
            session.Server.ServiceProvider.GetRequiredService<ControlSessions>().Connect(session.SessionID);
            return ValueTask.CompletedTask;
        },
        onClosed: (session, _) =>
        {
            session.Server.ServiceProvider.GetRequiredService<ControlSessions>().Disconnect(session.SessionID);
            return ValueTask.CompletedTask;
        })
    .ConfigureSuperSocket(options =>
    {
        options.Name = "MServer.Online";
        options.AddListener(new ListenOptions
        {
            Ip = "127.0.0.1",
            Port = port,
            AuthenticationOptions = new ServerAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateOptions = new CertificateOptions
                {
                    FilePath = certificatePath,
                    Password = certificatePassword
                }
            }
        });
    })
    .Build();

await host.RunAsync();

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"缺少环境变量 {name}。");
