using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using GameServer.Data;
using System.IO;

namespace GameServer.Infrastructure;

/// <summary>
/// 数据库初始化器
/// 负责在服务器启动时检查并自动执行 SQL 初始化脚本
/// </summary>
public class DbInitializer
{
    private readonly GameDbContext _dbContext;
    private readonly ILogger<DbInitializer> _logger;

    public DbInitializer(GameDbContext dbContext, ILogger<DbInitializer> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    /// <summary>
    /// 执行初始化逻辑
    /// </summary>
    public async Task<bool> InitializeAsync()
    {
        try
        {
            _logger.LogInformation("========================================");
            _logger.LogInformation("检查数据库初始化状态...");
            
            // 检查数据库连接
            var canConnect = await _dbContext.Database.CanConnectAsync();
            if (!canConnect)
            {
                // 如果连不上，有可能是数据库根本就不存在，我们要先确保库被创建
                _logger.LogWarning("无法连接到数据库，尝试创建数据库结构...");
                // EnsureCreated 不会执行 init.sql 的全部脚本，但会建库建表
                // 因此我们不在这里用 EnsureCreated建表，而是直接去执行 init.sql
            }

            // 检查 users 表是否存在
            // MySqlCoreEF 中的 ExecuteSqlRaw 可以执行复杂的脚本，但首先需要连接到 Server
            if (await IsInitializedAsync())
            {
                _logger.LogInformation("✅ 数据库已初始化，跳过执行脚本。");
                _logger.LogInformation("========================================");
                return true;
            }

            _logger.LogWarning("⚠️ 检测到关键表缺失，准备执行自动初始化脚本...");

            var sqlFile = Path.Combine(AppContext.BaseDirectory, "sql", "init.sql");
            if (!File.Exists(sqlFile))
            {
                // 如果打包后 sql 文件夹位置不同，尝试寻找项目根目录的 sql
                sqlFile = Path.Combine(Directory.GetCurrentDirectory(), "sql", "init.sql");
            }

            if (!File.Exists(sqlFile))
            {
                _logger.LogError("❌ 找不到数据库初始化脚本: {File}", sqlFile);
                return false;
            }

            _logger.LogInformation("正在读取并执行脚本: {File}", sqlFile);
            var sqlScript = await File.ReadAllTextAsync(sqlFile);

            // MySqlConnector / EF Core MySqlProvider 支持执行多语句
            // 对于 USE gameserver 这种语句，可能会导致问题，我们先尝试原样执行
            // 如果遇到 DELIMITER 等特殊语法则需要拆分，但 init.sql 目前看起来比较干净
            
            // 确保创建数据库和表
            await _dbContext.Database.ExecuteSqlRawAsync(sqlScript);

            _logger.LogInformation("✅ 自动初始化脚本执行完毕！");
            _logger.LogInformation("========================================");
            
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ 自动初始化过程中发生异常");
            return false;
        }
    }

    private async Task<bool> IsInitializedAsync()
    {
        try
        {
            // 通过尝试查一查 users 表是否存在来判断
            // 如果表不存在，会抛出异常
            var count = await _dbContext.Users.CountAsync();
            return true; 
        }
        catch
        {
            // 异常通常是 Table doesn't exist 或者是 Unknown database
            return false;
        }
    }
}
