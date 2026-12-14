using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Models;

namespace SmartShop.Api.Data;

public sealed class SmartShopDbContext(DbContextOptions<SmartShopDbContext> options) : DbContext(options)
{
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Color> Colors => Set<Color>();
    public DbSet<Size> Sizes => Set<Size>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<ProductEmbedding> ProductEmbeddings => Set<ProductEmbedding>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProductEmbedding>(entity =>
        {
            entity.HasKey(embedding => embedding.ProductId);
            entity.Property(embedding => embedding.Embedding).HasColumnType("real[]").IsRequired();
            entity.Property(embedding => embedding.ModelId).HasMaxLength(100).IsRequired();
            entity.Property(embedding => embedding.ContentHash).HasMaxLength(64).IsRequired();
            entity.HasOne(embedding => embedding.Product)
                .WithOne()
                .HasForeignKey<ProductEmbedding>(embedding => embedding.ProductId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatSession>(entity =>
        {
            entity.ToTable("Sessions");
            entity.Property(session => session.OwnerTokenHash).HasMaxLength(64).IsRequired();
            entity.Property(session => session.FiltersJson).HasColumnType("jsonb").IsRequired();
            entity.Property(session => session.PreferencesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(session => session.LastResultsJson).HasColumnType("jsonb").IsRequired();
            entity.Property(session => session.PendingClarificationJson).HasColumnType("jsonb");
            // שדות העימוד. ערך ברירת מחדל ב-DB ('[]') כדי ששורות קיימות, וגם שורות שגרסה v4 יוצרת
            // (שלא מכירה את העמודה), יהיו תקינות. כך אפשר לחזור ל-v4 בלי להסיר את העמודות.
            entity.Property(session => session.SearchKey).HasMaxLength(64);
            entity.Property(session => session.ShownProductIdsJson).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'[]'::jsonb");
            entity.Property(session => session.Version).IsConcurrencyToken();
            entity.HasIndex(session => session.ExpiresAt);
        });

        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.ToTable("Messages");
            entity.Property(message => message.Role).HasMaxLength(20).IsRequired();
            entity.Property(message => message.Content).HasMaxLength(4000).IsRequired();
            entity.HasIndex(message => new { message.SessionId, message.Id });
            entity.HasOne(message => message.Session)
                .WithMany(session => session.Messages)
                .HasForeignKey(message => message.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentRun>(entity =>
        {
            entity.ToTable("AgentRuns");
            entity.HasKey(run => run.RunId);
            entity.Property(run => run.UserMessage).HasMaxLength(4000).IsRequired();
            entity.Property(run => run.WorkingStateJson).HasColumnType("jsonb").IsRequired();
            entity.Property(run => run.ToolReceiptsJson).HasColumnType("jsonb").IsRequired();
            entity.Property(run => run.Status).HasMaxLength(20).IsRequired();
            entity.Property(run => run.Revision).IsConcurrencyToken();
            entity.HasIndex(run => run.SessionId);
            entity.HasIndex(run => run.ExpiresAt);
            entity.HasOne<ChatSession>()
                .WithMany()
                .HasForeignKey(run => run.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Category>(entity =>
        {
            entity.Property(category => category.NameHe).HasMaxLength(100).IsRequired();
            entity.Property(category => category.Slug).HasMaxLength(100).IsRequired();
            entity.HasIndex(category => category.Slug).IsUnique();
        });

        modelBuilder.Entity<Color>(entity =>
        {
            entity.Property(color => color.NameHe).HasMaxLength(60).IsRequired();
            entity.Property(color => color.Slug).HasMaxLength(60).IsRequired();
            entity.Property(color => color.HexCode).HasMaxLength(7).IsRequired();
            entity.HasIndex(color => color.Slug).IsUnique();
        });

        modelBuilder.Entity<Size>(entity =>
        {
            entity.Property(size => size.Value).HasMaxLength(30).IsRequired();
            entity.Property(size => size.SizeSystem).HasMaxLength(20).IsRequired();
            entity.Property(size => size.SizeType).HasMaxLength(30).IsRequired();
            entity.HasIndex(size => new { size.Value, size.SizeSystem, size.SizeType }).IsUnique();
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.Property(product => product.Name).HasMaxLength(200).IsRequired();
            entity.Property(product => product.Description).HasMaxLength(2000).IsRequired();
            entity.Property(product => product.TargetAudience).HasMaxLength(30).IsRequired();
            entity.Property(product => product.Tags).HasColumnType("text[]").IsRequired();
            entity.Property(product => product.ImagePath).HasMaxLength(500);
            entity.HasIndex(product => product.Name);
            entity.HasIndex(product => product.TargetAudience);
            entity.HasIndex(product => product.CategoryId);
            entity.HasOne(product => product.Category)
                .WithMany(category => category.Products)
                .HasForeignKey(product => product.CategoryId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProductVariant>(entity =>
        {
            entity.Property(variant => variant.SKU).HasMaxLength(80).IsRequired();
            entity.Property(variant => variant.Price).HasPrecision(10, 2);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("CK_ProductVariants_Price_NonNegative", "\"Price\" >= 0");
                table.HasCheckConstraint("CK_ProductVariants_Stock_NonNegative", "\"StockQuantity\" >= 0");
            });
            entity.HasIndex(variant => variant.SKU).IsUnique();
            entity.HasIndex(variant => new { variant.ProductId, variant.ColorId, variant.SizeId }).IsUnique();
            entity.HasIndex(variant => new { variant.ColorId, variant.SizeId, variant.Price, variant.StockQuantity });
            entity.HasOne(variant => variant.Product)
                .WithMany(product => product.Variants)
                .HasForeignKey(variant => variant.ProductId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(variant => variant.Color)
                .WithMany(color => color.ProductVariants)
                .HasForeignKey(variant => variant.ColorId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(variant => variant.Size)
                .WithMany(size => size.ProductVariants)
                .HasForeignKey(variant => variant.SizeId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}