using Microsoft.EntityFrameworkCore;

namespace TicketTriage.Api;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<Agent> Agents => Set<Agent>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {

        // Record the extension so migrations can set up new databases
        modelBuilder.HasPostgresExtension("pg_trgm");

        var ticket = modelBuilder.Entity<Ticket>();

        // Subject matches receive more weight than description matches
        ticket.Property(t => t.SearchVector)
            .HasComputedColumnSql(
                """
        setweight(
            to_tsvector('english', coalesce("Subject", '')), 'A'
        ) ||
        setweight(
            to_tsvector('english', coalesce("Description", '')), 'B'
        )
        """,
                stored: true);

        // Full-text search index
        ticket.HasIndex(t => t.SearchVector)
            .HasMethod("gin");

        // Typo-tolerant search indexes.
        ticket.HasIndex(t => t.Subject)
            .HasMethod("gin")
            .HasOperators("gin_trgm_ops");

        ticket.HasIndex(t => t.Description)
            .HasMethod("gin")
            .HasOperators("gin_trgm_ops");
            

        modelBuilder.Entity<Ticket>()
        .Property(t => t.Status)
        .HasConversion<string>();

        modelBuilder.Entity<Agent>()
        .Property(a => a.Role)
        .HasConversion<string>();

        modelBuilder.Entity<Agent>()
        .HasIndex(a => a.Email)
        .IsUnique();

        base.OnModelCreating(modelBuilder);
    }
}