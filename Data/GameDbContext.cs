using Microsoft.EntityFrameworkCore;
using GameServer.Data.Entities;

namespace GameServer.Data;

/// <summary>
/// 游戏数据库上下文
/// </summary>
public class GameDbContext : DbContext
{
    public GameDbContext(DbContextOptions<GameDbContext> options) : base(options)
    {
    }

    // ========== 用户相关 ==========
    public DbSet<User> Users { get; set; } = null!;
    public DbSet<Player> Players { get; set; } = null!;
    
    // ========== 背包相关 ==========
    public DbSet<PlayerItem> PlayerItems { get; set; } = null!;
    
    // ========== 社交相关 ==========
    public DbSet<Friendship> Friendships { get; set; } = null!;
    public DbSet<Mail> Mails { get; set; } = null!;
    
    // ========== 任务相关 ==========
    public DbSet<PlayerQuest> PlayerQuests { get; set; } = null!;
    
    // ========== 战斗相关 ==========
    public DbSet<BattleRecord> BattleRecords { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // User
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("users");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.Username).HasColumnName("username");
            entity.Property(e => e.Email).HasColumnName("email");
            entity.Property(e => e.PasswordHash).HasColumnName("password_hash");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.LastLoginAt).HasColumnName("last_login_at");
            entity.Property(e => e.IsBanned).HasColumnName("is_banned");
            entity.Property(e => e.BannedUntil).HasColumnName("banned_until");
            entity.HasIndex(e => e.Username).IsUnique();
            entity.HasIndex(e => e.Email).IsUnique();
        });

        // Player
        modelBuilder.Entity<Player>(entity =>
        {
            entity.ToTable("players");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.Name).HasColumnName("name");
            entity.Property(e => e.Level).HasColumnName("level");
            entity.Property(e => e.Exp).HasColumnName("exp");
            entity.Property(e => e.SceneId).HasColumnName("scene_id");
            entity.Property(e => e.PosX).HasColumnName("pos_x");
            entity.Property(e => e.PosY).HasColumnName("pos_y");
            entity.Property(e => e.PosZ).HasColumnName("pos_z");
            entity.Property(e => e.Gold).HasColumnName("gold");
            entity.Property(e => e.Diamond).HasColumnName("diamond");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            entity.Property(e => e.IsDeleted).HasColumnName("is_deleted");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.HasIndex(e => e.Name).IsUnique();
            entity.HasIndex(e => e.UserId);
            entity.HasOne<User>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // PlayerItem
        modelBuilder.Entity<PlayerItem>(entity =>
        {
            entity.ToTable("player_items");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.PlayerId).HasColumnName("player_id");
            entity.Property(e => e.ItemId).HasColumnName("item_id");
            entity.Property(e => e.Count).HasColumnName("count");
            entity.Property(e => e.Slot).HasColumnName("slot");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(e => e.PlayerId);
        });

        // Friendship
        modelBuilder.Entity<Friendship>(entity =>
        {
            entity.ToTable("friendships");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.PlayerId).HasColumnName("player_id");
            entity.Property(e => e.FriendId).HasColumnName("friend_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(e => e.PlayerId);
            entity.HasIndex(e => new { e.PlayerId, e.FriendId }).IsUnique();
        });

        // Mail
        modelBuilder.Entity<Mail>(entity =>
        {
            entity.ToTable("mails");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.SenderId).HasColumnName("sender_id");
            entity.Property(e => e.ReceiverId).HasColumnName("receiver_id");
            entity.Property(e => e.Title).HasColumnName("title");
            entity.Property(e => e.Content).HasColumnName("content");
            entity.Property(e => e.Attachments).HasColumnName("attachments");
            entity.Property(e => e.IsRead).HasColumnName("is_read");
            entity.Property(e => e.IsCollected).HasColumnName("is_collected");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.ExpireAt).HasColumnName("expire_at");
            entity.HasIndex(e => e.ReceiverId);
        });

        // PlayerQuest
        modelBuilder.Entity<PlayerQuest>(entity =>
        {
            entity.ToTable("player_quests");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.PlayerId).HasColumnName("player_id");
            entity.Property(e => e.QuestId).HasColumnName("quest_id");
            entity.Property(e => e.Status).HasColumnName("status");
            entity.Property(e => e.Progress).HasColumnName("progress");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.CompletedAt).HasColumnName("completed_at");
            entity.HasIndex(e => e.PlayerId);
        });

        // BattleRecord
        modelBuilder.Entity<BattleRecord>(entity =>
        {
            entity.ToTable("battle_records");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.RoomId).HasColumnName("room_id");
            entity.Property(e => e.WinnerTeam).HasColumnName("winner_team");
            entity.Property(e => e.Duration).HasColumnName("duration");
            entity.Property(e => e.PlayerIds).HasColumnName("player_ids");
            entity.Property(e => e.ReplayData).HasColumnName("replay_data");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(e => e.CreatedAt);
        });
    }
}
