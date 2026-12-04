using System.Text;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Jidota.Data;

/// <summary>
/// The only <c>DbContext</c> of jidota (ARCHITECTURE.md §2.1, §4 privilege rules): other modules read
/// and write through it, created by <see cref="JidotaDatabase.CreateContext"/>.
/// <para>
/// Two rules of §5 are enforced here, whatever the caller: a job is never deleted, and a job event is
/// never updated or deleted (append-only). The migration adds the same refusal as database triggers, so
/// a bulk <c>ExecuteDelete</c> / <c>ExecuteUpdate</c> or plain SQL cannot go around it either.
/// </para>
/// </summary>
internal sealed class JidotaDbContext(DbContextOptions<JidotaDbContext> options) : DbContext(options)
{
    /// <summary>The one job-id sequence, across all repositories (§5).</summary>
    public const string JobSequence = "job_id_seq";

    public DbSet<Job> Jobs => Set<Job>();

    public DbSet<JobEvent> JobEvents => Set<JobEvent>();

    public DbSet<ReviewRound> ReviewRounds => Set<ReviewRound>();

    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();

    public DbSet<ToolCall> ToolCalls => Set<ToolCall>();

    public DbSet<RunLine> RunLines => Set<RunLine>();

    public DbSet<PullRequestRecord> PullRequests => Set<PullRequestRecord>();

    public DbSet<JobWorkItem> JobWorkItems => Set<JobWorkItem>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RefuseForbiddenChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RefuseForbiddenChanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // §5: a job is never deleted; job events are append-only.
    private void RefuseForbiddenChanges()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry is { Entity: Job, State: EntityState.Deleted })
                throw new InvalidOperationException("A job is never deleted (ARCHITECTURE.md §5).");
            if (entry is { Entity: JobEvent, State: EntityState.Deleted or EntityState.Modified })
                throw new InvalidOperationException("Job events are append-only: never updated or deleted (ARCHITECTURE.md §5).");
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasSequence<long>(JobSequence);

        model.Entity<Job>(job =>
        {
            job.ToTable("jobs");
            job.HasKey(j => j.Id);
            job.Property(j => j.Stage).HasConversion(Words.JobStage);
            job.Property(j => j.Outcome).HasConversion(Words.JobOutcome);
            job.Property(j => j.Touches).HasColumnType("text[]");
            job.OwnsMany(j => j.Commits, commits => commits.ToJson("commits"));
            job.OwnsMany(j => j.TestCounts, counts => counts.ToJson("test_counts"));
            job.HasIndex(j => j.Stage);
            job.HasIndex(j => j.TicketUrl);
        });

        model.Entity<JobEvent>(e =>
        {
            e.ToTable("job_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion(Words.JobEventKind);
            e.Property(x => x.FromStage).HasConversion(Words.JobStage);
            e.Property(x => x.ToStage).HasConversion(Words.JobStage);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ReviewRound>(round =>
        {
            round.ToTable("review_rounds");
            round.HasKey(r => r.Id);
            round.HasIndex(r => new { r.JobId, r.Number }).IsUnique();
            round.OwnsMany(r => r.Verdicts, verdicts =>
            {
                verdicts.ToJson("verdicts");
                verdicts.Property(v => v.Verdict).HasConversion(Words.Verdict);
            });
            round.HasOne<Job>().WithMany().HasForeignKey(r => r.JobId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<AgentRun>(run =>
        {
            run.ToTable("agent_runs");
            run.HasKey(r => r.Id);
            run.Property(r => r.EndStatus).HasConversion(Words.RunEndStatus);
            // As reported: total_cost_usd has more decimals than cents.
            run.Property(r => r.TotalCostUsd).HasColumnType("numeric");
            run.HasIndex(r => r.JobId);
            run.HasIndex(r => r.EndStatus);
            run.HasOne<Job>().WithMany().HasForeignKey(r => r.JobId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ToolCall>(call =>
        {
            call.ToTable("tool_calls");
            call.HasKey(c => c.Id);
            call.Property(c => c.Order).HasColumnName("seq");
            call.HasIndex(c => new { c.RunId, c.Order }).IsUnique();
            call.HasOne<AgentRun>().WithMany().HasForeignKey(c => c.RunId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<RunLine>(line =>
        {
            line.ToTable("run_lines");
            line.Property(l => l.Order).HasColumnName("seq");
            line.HasKey(l => new { l.RunId, l.Order });
            line.HasOne<AgentRun>().WithMany().HasForeignKey(l => l.RunId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<PullRequestRecord>(pr =>
        {
            pr.ToTable("pull_requests");
            pr.HasKey(p => p.Id);
            pr.Property(p => p.Host).HasConversion(Words.PullRequestHost);
            pr.Property(p => p.State).HasConversion(Words.PullRequestState);
            pr.HasIndex(p => p.Url).IsUnique();
            pr.HasIndex(p => p.JobId);
            pr.HasOne<Job>().WithMany().HasForeignKey(p => p.JobId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<JobWorkItem>(item =>
        {
            item.ToTable("job_work_items");
            item.Property(i => i.Tracker).HasConversion(Words.Tracker);
            item.HasKey(i => new { i.JobId, i.Tracker, i.ItemId });
            item.HasOne<Job>().WithMany().HasForeignKey(i => i.JobId).OnDelete(DeleteBehavior.Restrict);
        });

        UseSnakeCase(model);
    }

    /// <summary>
    /// snake_case for every column and every JSON property, like the table names: the schema reads the
    /// same in SQL as in the architecture (<c>total_cost_usd</c>, <c>num_turns</c>…). Names set
    /// explicitly above (<c>seq</c>, the JSON columns) are kept.
    /// </summary>
    private static void UseSnakeCase(ModelBuilder model)
    {
        foreach (var entity in model.Model.GetEntityTypes())
        {
            if (entity.IsMappedToJson())
            {
                foreach (var property in entity.GetProperties().Where(p => !p.IsKey() && !p.IsShadowProperty()))
                    property.SetJsonPropertyName(SnakeCase(property.Name));
                continue;
            }

            foreach (var property in entity.GetProperties())
            {
                if (property.GetColumnName() == property.Name)
                    property.SetColumnName(SnakeCase(property.Name));
            }

            foreach (var key in entity.GetKeys())
                key.SetName(SnakeCase(key.GetName()!));
            foreach (var foreignKey in entity.GetForeignKeys())
                foreignKey.SetConstraintName(SnakeCase(foreignKey.GetConstraintName()!));
            foreach (var index in entity.GetIndexes())
                index.SetDatabaseName(SnakeCase(index.GetDatabaseName()!));
        }
    }

    // TotalCostUsd -> total_cost_usd; IX_jobs_Stage -> ix_jobs_stage.
    internal static string SnakeCase(string name)
    {
        var result = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
                result.Append('_');
            result.Append(char.ToLowerInvariant(c));
        }
        return result.ToString();
    }

    /// <summary>
    /// Enumerations stored as the words of the architecture and of the agent files, not as numbers:
    /// <c>needs-human</c>, <c>PASS</c>, <c>permission_denied</c>… A word the code does not know is an
    /// error when read, never a silent default.
    /// </summary>
    internal static class Words
    {
        public static readonly ValueConverter<JobStage, string> JobStage = Of(
            (Data.JobStage.Created, "created"), (Data.JobStage.Build, "build"), (Data.JobStage.Review, "review"),
            (Data.JobStage.Rework, "rework"), (Data.JobStage.Approve, "approve"), (Data.JobStage.Pr, "pr"),
            (Data.JobStage.Blocked, "blocked"), (Data.JobStage.NeedsHuman, "needs-human"),
            (Data.JobStage.Done, "done"), (Data.JobStage.Cancelled, "cancelled"));

        public static readonly ValueConverter<JobOutcome, string> JobOutcome = Of(
            (Data.JobOutcome.Done, "done"), (Data.JobOutcome.NeedsHuman, "needs-human"),
            (Data.JobOutcome.Blocked, "blocked"), (Data.JobOutcome.Cancelled, "cancelled"));

        public static readonly ValueConverter<JobEventKind, string> JobEventKind = Of(
            (Data.JobEventKind.Transition, "transition"), (Data.JobEventKind.HumanAction, "human-action"));

        public static readonly ValueConverter<Verdict, string> Verdict = Of(
            (Data.Verdict.Pending, "pending"), (Data.Verdict.Pass, "PASS"),
            (Data.Verdict.Changes, "CHANGES"), (Data.Verdict.Invalid, "INVALID"));

        public static readonly ValueConverter<RunEndStatus, string> RunEndStatus = Of(
            (Data.RunEndStatus.Running, "running"), (Data.RunEndStatus.Finished, "finished"),
            (Data.RunEndStatus.Timeout, "timeout"), (Data.RunEndStatus.Budget, "budget"),
            (Data.RunEndStatus.Crashed, "crashed"), (Data.RunEndStatus.Cancelled, "cancelled"),
            (Data.RunEndStatus.Quota, "quota"), (Data.RunEndStatus.Auth, "auth"),
            (Data.RunEndStatus.PermissionDenied, "permission_denied"));

        public static readonly ValueConverter<PullRequestHost, string> PullRequestHost = Of(
            (Data.PullRequestHost.GitHub, "github"), (Data.PullRequestHost.AzureDevOps, "azure-devops"));

        public static readonly ValueConverter<PullRequestState, string> PullRequestState = Of(
            (Hosts.PullRequestState.Open, "open"), (Hosts.PullRequestState.Merged, "merged"),
            (Hosts.PullRequestState.Closed, "closed"));

        public static readonly ValueConverter<Tracker, string> Tracker = Of(
            (Spec.Tracker.AzureDevOps, "azure-devops"), (Spec.Tracker.GitHub, "github"), (Spec.Tracker.Other, "other"));

        private static ValueConverter<T, string> Of<T>(params (T Value, string Word)[] words) where T : struct, Enum
        {
            if (words.Length != Enum.GetValues<T>().Length)
                throw new InvalidOperationException($"Every {typeof(T).Name} needs its stored word.");
            var toWord = words.ToDictionary(w => w.Value, w => w.Word);
            var toValue = words.ToDictionary(w => w.Word, w => w.Value);
            return new ValueConverter<T, string>(
                value => toWord[value],
                word => toValue[word]);
        }
    }
}

/// <summary>
/// Used only by <c>dotnet ef migrations add</c>: building a migration needs the model, not a database,
/// so the connection string points nowhere.
/// </summary>
internal sealed class JidotaDbContextDesignFactory : IDesignTimeDbContextFactory<JidotaDbContext>
{
    public JidotaDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<JidotaDbContext>().UseNpgsql("Host=design-time-only").Options);
}
