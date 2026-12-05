using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using FrostTak.Domain.Access;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Delivery;
using FrostTak.Domain.Federation;
using FrostTak.Domain.Gateways;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Meshtastic;
using FrostTak.Domain.Missions;
using FrostTak.Domain.Pki;
using FrostTak.Domain.Plugins;

namespace FrostTak.Infrastructure.Persistence;

/// <summary>
/// Stores <see cref="DateTimeOffset"/> as UTC ticks (long). SQLite cannot
/// translate <c>DateTimeOffset</c> comparisons in a query; ticks sort and
/// compare correctly on every provider. All server times are UTC, so the
/// round-trip to a zero offset is lossless.
/// </summary>
public sealed class DateTimeOffsetToTicksConverter()
    : ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));

/// <summary>
/// EF Core persistence root. Uses the same factory + EnsureCreated bootstrap as
/// FT-ESS so a zero-config SQLite run works out of the box; Postgres is a
/// provider swap in <c>Program.cs</c>. Persistence records are deliberately
/// separate from the domain aggregates and mapped at the store boundary.
/// </summary>
public sealed class TakDbContext(DbContextOptions<TakDbContext> options) : DbContext(options)
{
    public DbSet<StoredCotEvent> CotEvents => Set<StoredCotEvent>();

    public DbSet<StoredEud> Euds => Set<StoredEud>();

    // --- admin-configuration entities (domain classes mapped directly) ---
    public DbSet<Mission> Missions => Set<Mission>();

    public DbSet<FrostTak.Domain.Comms.Note> Notes => Set<FrostTak.Domain.Comms.Note>();

    public DbSet<FrostTak.Domain.Jobs.ScheduledJob> ScheduledJobs => Set<FrostTak.Domain.Jobs.ScheduledJob>();

    public DbSet<MissionSubscription> MissionSubscriptions => Set<MissionSubscription>();

    public DbSet<FederationConnection> Federations => Set<FederationConnection>();

    public DbSet<DataPackage> DataPackages => Set<DataPackage>();

    public DbSet<DeviceDelivery> DeviceDeliveries => Set<DeviceDelivery>();

    public DbSet<Group> Groups => Set<Group>();

    public DbSet<Role> Roles => Set<Role>();

    public DbSet<UserChannel> UserChannels => Set<UserChannel>();

    public DbSet<DeviceChannelMute> DeviceChannelMutes => Set<DeviceChannelMute>();

    public DbSet<UserGroup> UserGroups => Set<UserGroup>();

    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();

    public DbSet<GroupChannel> GroupChannels => Set<GroupChannel>();

    public DbSet<PluginDescriptor> Plugins => Set<PluginDescriptor>();

    public DbSet<User> Users => Set<User>();

    public DbSet<AuthToken> AuthTokens => Set<AuthToken>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<Gateway> Gateways => Set<Gateway>();

    public DbSet<GatewayChatQueueItem> GatewayChatQueue => Set<GatewayChatQueueItem>();

    public DbSet<GatewayMessageLog> GatewayMessageLog => Set<GatewayMessageLog>();

    public DbSet<IssuedCertificate> IssuedCertificates => Set<IssuedCertificate>();

    public DbSet<OtsGroupMember> OtsGroupMembers => Set<OtsGroupMember>();

    public DbSet<OtsQrToken> OtsQrTokens => Set<OtsQrToken>();

    public DbSet<MeshtasticChannel> MeshtasticChannels => Set<MeshtasticChannel>();

    public DbSet<MeshtasticNode> MeshtasticNodes => Set<MeshtasticNode>();

    public DbSet<FrostTak.Domain.Settings.ServerSetting> ServerSettings => Set<FrostTak.Domain.Settings.ServerSetting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToTicksConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<StoredCotEvent>(e =>
        {
            e.ToTable("cot_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Uid).IsRequired();
            e.Property(x => x.Type).IsRequired();
            e.HasIndex(x => x.Uid);
            e.HasIndex(x => x.ReceivedAt);
        });

        b.Entity<StoredEud>(e =>
        {
            e.ToTable("euds");
            e.HasKey(x => x.Uid);
            e.HasIndex(x => x.LastSeen);
        });

        // Admin entities: string Id key (EF convention), explicit table names.
        b.Entity<Mission>(e => { e.ToTable("missions"); e.HasKey(x => x.Id); });
        b.Entity<MissionSubscription>(e => { e.ToTable("mission_subscriptions"); e.HasKey(x => x.Id); });
        b.Entity<FederationConnection>(e => { e.ToTable("federations"); e.HasKey(x => x.Id); });
        b.Entity<DataPackage>(e =>
        {
            e.ToTable("data_packages");
            e.HasKey(x => x.Id);
            e.Ignore(x => x.AssignedGroups); // computed
            // Multi-group RBAC scope stored as a comma-joined column.
            var groupsConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<List<string>, string>(
                v => string.Join(',', v),
                v => string.IsNullOrEmpty(v) ? new List<string>() : v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList());
            var groupsComparer = new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<string>>(
                (a, c) => (a ?? new List<string>()).SequenceEqual(c ?? new List<string>()),
                v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode())),
                v => v.ToList());
            e.Property(x => x.Groups).HasConversion(groupsConverter, groupsComparer);
        });
        b.Entity<DeviceDelivery>(e =>
        {
            e.ToTable("device_deliveries");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.EudUid);
            e.HasIndex(x => new { x.EudUid, x.ItemType, x.ItemKey }).IsUnique();
        });
        b.Entity<Group>(e => { e.ToTable("groups"); e.HasKey(x => x.Id); });
        b.Entity<Role>(e => { e.ToTable("roles"); e.HasKey(x => x.Id); });
        b.Entity<UserChannel>(e => { e.ToTable("user_channels"); e.HasKey(x => x.Id); e.HasIndex(x => x.Username); });
        b.Entity<DeviceChannelMute>(e =>
        {
            e.ToTable("device_channel_mutes");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Username);
            e.HasIndex(x => new { x.Username, x.DeviceUid });
        });
        b.Entity<UserGroup>(e => { e.ToTable("user_groups"); e.HasKey(x => x.Id); });
        b.Entity<GroupMember>(e => { e.ToTable("group_members"); e.HasKey(x => x.Id); e.HasIndex(x => x.Username); });
        b.Entity<GroupChannel>(e => { e.ToTable("group_channels"); e.HasKey(x => x.Id); e.HasIndex(x => x.GroupName); });
        b.Entity<PluginDescriptor>(e => { e.ToTable("plugins"); e.HasKey(x => x.Id); });
        b.Entity<User>(e => { e.ToTable("users"); e.HasKey(x => x.Id); });
        b.Entity<AuthToken>(e => { e.ToTable("auth_tokens"); e.HasKey(x => x.Id); });
        b.Entity<ApiKey>(e => { e.ToTable("api_keys"); e.HasKey(x => x.Id); e.HasIndex(x => x.KeyHash).IsUnique(); });
        b.Entity<Gateway>(e => { e.ToTable("gateways"); e.HasKey(x => x.Id); e.HasIndex(x => x.ApiKeyId); e.HasIndex(x => x.LastHeartbeat); });
        b.Entity<GatewayChatQueueItem>(e =>
        {
            e.ToTable("gateway_chat_queue");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.GatewayId, x.Status });
            e.HasIndex(x => x.EnqueuedAt);
        });
        b.Entity<GatewayMessageLog>(e =>
        {
            e.ToTable("gateway_message_log");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.GatewayId, x.CreatedAt });
            e.HasIndex(x => x.CotUid);
        });
        b.Entity<IssuedCertificate>(e => { e.ToTable("issued_certificates"); e.HasKey(x => x.Id); });
        b.Entity<OtsGroupMember>(e => { e.ToTable("ots_group_members"); e.HasKey(x => x.Id); e.HasIndex(x => x.Username); });
        b.Entity<OtsQrToken>(e => { e.ToTable("ots_qr_tokens"); e.HasKey(x => x.Id); });
        b.Entity<MeshtasticChannel>(e => { e.ToTable("meshtastic_channels"); e.HasKey(x => x.Id); });
        b.Entity<MeshtasticNode>(e => { e.ToTable("meshtastic_nodes"); e.HasKey(x => x.Id); e.HasIndex(x => x.LastSeen); e.HasIndex(x => x.SourceGatewayId); });
    }

    public static async Task EnsureCreatedAsync(IDbContextFactory<TakDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();

        // EnsureCreated is a no-op on an existing database, so entities added
        // after first boot would be missing their tables. Replay the model's
        // create script additively: every statement runs as IF NOT EXISTS (both
        // Postgres and SQLite support it for tables and indexes) and failures on
        // pre-existing objects are ignored. Additive-only by design — column
        // changes still need a real migration story.
        var script = db.Database.GenerateCreateScript()
            .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ")
            .Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ")
            .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ");
        foreach (var statement in script.Split(';'))
        {
            var sql = statement.Trim();
            if (sql.Length == 0)
            {
                continue;
            }

            try
            {
                await db.Database.ExecuteSqlRawAsync(sql);
            }
            catch (Exception)
            {
                // already exists / provider quirk — additive best-effort only
            }
        }

        // Additive COLUMN self-heal: CREATE TABLE IF NOT EXISTS leaves an existing
        // table with its old columns, so a property added to an entity (e.g. the
        // takv device/os fields) would be missing its column and every query that
        // SELECTs it fails. Add each model column if absent — Postgres via ADD
        // COLUMN IF NOT EXISTS, SQLite via try/ignore (it has no IF NOT EXISTS).
        var isPg = db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var tableName = entity.GetTableName();
            if (tableName is null)
            {
                continue;
            }

            var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
            foreach (var prop in entity.GetProperties())
            {
                var column = prop.GetColumnName(store);
                var type = prop.GetColumnType(store);
                if (column is null || type is null)
                {
                    continue;
                }

                // Nullable additions carry no default; non-nullable ones (e.g.
                // the OTS int ids on users/groups) need NOT NULL DEFAULT or
                // pre-existing rows hold NULL and fail to materialize.
                var suffix = "";
                if (!prop.IsNullable)
                {
                    var clr = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                    var literal = clr == typeof(string) ? "''"
                        : clr == typeof(bool) ? (isPg ? "false" : "0")
                        : "0";
                    suffix = $" NOT NULL DEFAULT {literal}";
                }

                var ddl = isPg
                    ? $"ALTER TABLE \"{tableName}\" ADD COLUMN IF NOT EXISTS \"{column}\" {type}{suffix}"
                    : $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{column}\" {type}{suffix}";
                try
                {
                    await db.Database.ExecuteSqlRawAsync(ddl);
                }
                catch (Exception)
                {
                    // column already present (SQLite duplicate) — ignore
                }
            }
        }

    // One-time legacy sweep: device mutes moved off user_channels onto the
        // device_channel_mutes overlay. The old MutedIn/MutedOut columns are no
        // longer mapped (the additive bootstrap cannot drop them), so raw SQL
        // zeroes them — mutes are convenience state, "audible" is the safe
        // default (same invariant as an admin re-grant). Mute-mirror rows
        // (CanIn and CanOut both false) granted nothing and only carried mutes,
        // so they go entirely. Best-effort: a database created after this
        // release has no Muted columns and the UPDATE just fails.
        var t = isPg ? "true" : "1";
        var f = isPg ? "false" : "0";
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE user_channels SET \"MutedIn\" = {f}, \"MutedOut\" = {f} WHERE \"MutedIn\" = {t} OR \"MutedOut\" = {t}");
        }
        catch (Exception)
        {
            // Muted columns absent — nothing to sweep
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                $"DELETE FROM user_channels WHERE \"CanIn\" = {f} AND \"CanOut\" = {f}");
        }
        catch (Exception)
        {
            // best-effort, same as the rest of the bootstrap
        }
    }

    /// <summary>
    /// Post-bootstrap schema audit. The additive DDL above deliberately swallows
    /// "already exists" errors, which also hides a genuinely failed CREATE or
    /// ALTER; the symptom is then a 500 on every request that touches the
    /// missing object. Returns the mapped tables/columns that still do not
    /// exist so startup can log them loudly instead of failing later,
    /// per-request, with an empty 500 body.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindMissingSchemaAsync(
        IDbContextFactory<TakDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        var isSqlite = db.Database.IsSqlite();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = isSqlite
                ? "SELECT name FROM sqlite_master WHERE type = 'table'"
                : "SELECT table_name FROM information_schema.tables " +
                  "WHERE table_schema NOT IN ('pg_catalog', 'information_schema')";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = isSqlite
                ? "SELECT m.name, p.name FROM sqlite_master m " +
                  "JOIN pragma_table_info(m.name) p WHERE m.type = 'table'"
                : "SELECT table_name, column_name FROM information_schema.columns " +
                  "WHERE table_schema NOT IN ('pg_catalog', 'information_schema')";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var table = reader.GetString(0);
                if (!columns.TryGetValue(table, out var set))
                {
                    columns[table] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                set.Add(reader.GetString(1));
            }
        }

        var missing = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table is null)
            {
                continue;
            }

            if (!tables.Contains(table))
            {
                missing.Add($"table {table}");
                continue;
            }

            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            foreach (var prop in entity.GetProperties())
            {
                var column = prop.GetColumnName(store);
                if (column is null)
                {
                    continue;
                }

                if (!columns.TryGetValue(table, out var set) || !set.Contains(column))
                {
                    missing.Add($"column {table}.{column}");
                }
            }
        }

        return missing;
    }
}

public sealed class StoredCotEvent
{
    public long Id { get; set; }
    public string Uid { get; set; } = "";
    public string Type { get; set; } = "";
    public string? How { get; set; }
    public DateTimeOffset Time { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset Stale { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    public double Hae { get; set; }
    public double Ce { get; set; }
    public double Le { get; set; }
    public string? Callsign { get; set; }
    public string? TeamName { get; set; }
    public string? TeamRole { get; set; }
    public string? DetailXml { get; set; }
    public string RawXml { get; set; } = "";
    public string SourceId { get; set; } = "";
    public string? Channels { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public sealed class StoredEud
{
    public string Uid { get; set; } = "";
    public string? Callsign { get; set; }
    public string? TeamName { get; set; }
    public string? TeamRole { get; set; }
    public string? Platform { get; set; }
    public string? TakVersion { get; set; }
    public string? Device { get; set; }
    public string? Os { get; set; }

    // Persistence-only binding columns (not part of the domain Eud record):
    // written by IEudBindingRecorder, never by the presence fold — EfPresenceStore
    // leaves them untouched so an upsert cannot erase an owner binding.
    public string? Username { get; set; }
    public string? PhoneNumber { get; set; }
    public string? LastIp { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    public double Hae { get; set; }
    public double Ce { get; set; }
    public double Le { get; set; }
    public DateTimeOffset LastSeen { get; set; }
}
