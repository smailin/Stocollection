using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed class LibraryDatabase
{
    internal static readonly string DataDirectory = Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameHub");

    internal const string TestedProgress = "Testado";
    private const int SchemaVersion = 14;
    private const string AutoTestedSetting = "library_auto_tested_steam";
    public static IReadOnlyList<string> ProgressOptions { get; } = ["Quero jogar", TestedProgress, "Jogando", "Zerado"];

    public Game[] Load()
    {
        Directory.CreateDirectory(DataDirectory);
        using var connection = CreateConnection();
        connection.Open();
        using (var transaction = connection.BeginTransaction())
        {
            using var version = connection.CreateCommand();
            version.Transaction = transaction;
            version.CommandText = "PRAGMA user_version";
            var current = (long)version.ExecuteScalar()!;
            if (current is < 0 or > SchemaVersion)
                throw new InvalidDataException("Versão do banco incompatível.");

            if (current < 2)
            {
                var seed = GameCatalog.LoadSeed();
                if (current == 0)
                    Import(connection, transaction, seed);

                UpgradeMetadata(connection, transaction, seed);
            }
            if (current < 3)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN metadata_edited INTEGER NOT NULL DEFAULT 0;
                    PRAGMA user_version = 3;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 4)
            {
                version.CommandText = """
                    WITH steam_ids(id, appid) AS (
                        VALUES ('baldurs-gate-3', '1086940'), ('elden-ring', '1245620'), ('chrono-trigger', '613830')
                    )
                    UPDATE games SET source = 'steam', external_id = (
                        SELECT appid FROM steam_ids WHERE steam_ids.id = games.id
                    )
                    WHERE source IS NULL AND external_id IS NULL AND EXISTS (
                        SELECT 1 FROM steam_ids WHERE steam_ids.id = games.id AND NOT EXISTS (
                            SELECT 1 FROM games AS imported
                            WHERE imported.source = 'steam' AND imported.external_id = steam_ids.appid
                        )
                    );
                    PRAGMA user_version = 4;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 5)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN store_checked_at TEXT;
                    PRAGMA user_version = 5;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 6)
            {
                version.CommandText = """
                    UPDATE games SET store_checked_at = NULL
                    WHERE source = 'steam' AND metadata_edited = 0 AND cover_file GLOB 'steam-*.jpg';
                    PRAGMA user_version = 6;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 7)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN store_profile TEXT;
                    PRAGMA user_version = 7;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 8)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN community_profile TEXT;
                    PRAGMA user_version = 8;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 9)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN igdb_profile TEXT;
                    CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    PRAGMA user_version = 9;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 10)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN is_hidden INTEGER NOT NULL DEFAULT 0 CHECK (is_hidden IN (0, 1));
                    PRAGMA user_version = 10;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 11)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN cover_override INTEGER NOT NULL DEFAULT 0;
                    PRAGMA user_version = 11;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 12)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN metadata_overrides TEXT NOT NULL DEFAULT '{}';
                    ALTER TABLE games ADD COLUMN added_at TEXT;
                    ALTER TABLE games ADD COLUMN modified_at TEXT;
                    UPDATE games SET metadata_overrides = json_object('Title', title, 'Platform', platform,
                        'Description', description, 'ReleaseDate', release_date, 'Developer', developer,
                        'Publisher', publisher, 'Genres', genres),
                        cover_override = CASE WHEN cover_file IS NOT NULL THEN 1 ELSE cover_override END
                    WHERE metadata_edited = 1;
                    CREATE TRIGGER games_added_at AFTER INSERT ON games WHEN NEW.added_at IS NULL
                    BEGIN
                        UPDATE games SET added_at = CURRENT_TIMESTAMP WHERE id = NEW.id;
                    END;
                    PRAGMA user_version = 12;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < 13)
            {
                version.CommandText = """
                    ALTER TABLE games ADD COLUMN steam_release_metadata TEXT;
                    ALTER TABLE games ADD COLUMN steam_release_checked_at TEXT;
                    PRAGMA user_version = 13;
                    """;
                version.ExecuteNonQuery();
            }

            if (current < SchemaVersion)
            {
                version.CommandText = """
                    UPDATE games SET
                        igdb_profile = NULLIF(igdb_profile, 'null'),
                        community_profile = NULLIF(community_profile, 'null')
                    WHERE lower(platform) IN ('switch 2', 'nintendo switch 2');
                    PRAGMA user_version = 14;
                    """;
                version.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        return ReadGames(connection, null, ReadDetailsOptions().Order);
    }

    public Game? ReadGame(string id, IEnumerable<string> order)
    {
        using var connection = CreateConnection();
        connection.Open();
        return ReadGames(connection, id, order).SingleOrDefault();
    }

    private static Game[] ReadGames(SqliteConnection connection, string? id, IEnumerable<string> order)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, platform, initials, color, description, is_favorite, progress,
                   cover_file, release_date, developer, publisher, genres, source, external_id, metadata_edited, is_hidden, cover_override,
                   metadata_overrides, added_at, modified_at, store_profile, community_profile, igdb_profile, steam_release_metadata
            FROM games WHERE ($id IS NULL OR id = $id) ORDER BY rowid
            """;
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var games = new List<Game>();
        while (reader.Read())
        {
            var game = new Game(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), false)
            {
                IsFavorite = reader.GetBoolean(6),
                Progress = ReadOptional(reader, 7),
                CoverFile = ReadOptional(reader, 8),
                ReleaseDate = DateOnly.TryParseExact(ReadOptional(reader, 9), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                Developer = ReadOptional(reader, 10),
                Publisher = ReadOptional(reader, 11),
                Genres = ReadOptional(reader, 12),
                Source = ReadOptional(reader, 13),
                ExternalId = ReadOptional(reader, 14),
                IsMetadataEdited = reader.GetBoolean(15),
                IsHidden = reader.GetBoolean(16),
                CoverOverride = reader.GetBoolean(17),
                AddedAt = ReadOptional(reader, 19),
                ModifiedAt = ReadOptional(reader, 20)
            };
            var overrides = JsonSerializer.Deserialize<Dictionary<string, string?>>(reader.GetString(18)) ?? new();
            var profiles = order.Select(provider =>
            {
                var profile = ReadProfile(reader, provider switch { "Steam" => 21, "Wikidata" => 22, _ => 23 });
                return provider == "Steam" && profile is not null && profile.Fields is null or { Count: 0 } ? profile with
                {
                    Fields = new()
                    {
                        ["Description"] = game.Description,
                        ["Developer"] = game.Developer,
                        ["Publisher"] = game.Publisher,
                        ["Genres"] = game.Genres
                    }
                } : profile;
            });
            var steamRelease = reader.IsDBNull(24) ? null : JsonSerializer.Deserialize<SteamReleaseInfo>(reader.GetString(24));
            games.Add(GameMetadata.Merge(game, profiles, overrides, steamRelease));
        }

        return games.ToArray();
    }

    public (string Id, uint AppId)[] SteamReleaseCandidates()
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, external_id FROM games
            WHERE source = 'steam' AND external_id IS NOT NULL AND
                (steam_release_checked_at IS NULL OR
                    (steam_release_checked_at <= datetime('now', '-7 days') AND
                     COALESCE(json_extract(steam_release_metadata, '$.Status'), '') <> 'Lançado'))
            ORDER BY steam_release_checked_at, rowid DESC
            """;
        using var reader = command.ExecuteReader();
        var games = new List<(string, uint)>();
        while (reader.Read())
            if (uint.TryParse(reader.GetString(1), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId != 0)
                games.Add((reader.GetString(0), appId));
        return games.ToArray();
    }

    public void SaveSteamReleases(IEnumerable<(string Id, SteamReleaseInfo? Release)> results)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE games SET steam_release_metadata = COALESCE($release, steam_release_metadata),
                steam_release_checked_at = CURRENT_TIMESTAMP WHERE id = $id AND source = 'steam'
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var release = command.Parameters.Add("$release", SqliteType.Text);
        foreach (var result in results)
        {
            id.Value = result.Id;
            release.Value = result.Release is null ? DBNull.Value : JsonSerializer.Serialize(result.Release);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public (int Added, int Updated) ImportSteam(IReadOnlyCollection<SteamGame> games, bool updateExisting = true)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO games (id, title, platform, initials, color, description, is_favorite, source, external_id)
            VALUES ($id, $title, 'Steam', $initials, '#234B63', '', 0, 'steam', $appid)
            ON CONFLICT(source, external_id) WHERE source IS NOT NULL AND external_id IS NOT NULL DO NOTHING
            """;
        var id = insert.Parameters.Add("$id", SqliteType.Text);
        var title = insert.Parameters.Add("$title", SqliteType.Text);
        var initials = insert.Parameters.Add("$initials", SqliteType.Text);
        var appId = insert.Parameters.Add("$appid", SqliteType.Text);

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE games SET title = $title, initials = $initials
            WHERE source = 'steam' AND external_id = $appid
                AND json_type(metadata_overrides, '$.Title') IS NULL AND title <> $title
            """;
        var updateTitle = update.Parameters.Add("$title", SqliteType.Text);
        var updateInitials = update.Parameters.Add("$initials", SqliteType.Text);
        var updateAppId = update.Parameters.Add("$appid", SqliteType.Text);
        using var savePlaytime = CreateSteamPlaytimeCommand(connection, transaction);

        var added = 0;
        var updated = 0;
        foreach (var game in games)
        {
            var externalId = game.AppId.ToString(CultureInfo.InvariantCulture);
            var name = game.Name ?? $"Steam App {externalId}";
            var abbreviation = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(2).Select(word => StringInfo.GetNextTextElement(word))).ToUpperInvariant();

            id.Value = $"steam:{externalId}";
            title.Value = name;
            initials.Value = abbreviation;
            appId.Value = externalId;
            if (insert.ExecuteNonQuery() == 1)
            {
                added++;
            }
            else if (updateExisting && game.Name is not null)
            {
                updateTitle.Value = name;
                updateInitials.Value = abbreviation;
                updateAppId.Value = externalId;
                updated += update.ExecuteNonQuery();
            }
            StoreSteamPlaytime(savePlaytime, game);
        }
        transaction.Commit();
        return (added, updated);
    }

    public EmulatorProfile[] ReadEmulatorProfiles()
    {
        try
        {
            return ReadSetting("emulator_profiles") is { } json
                ? JsonSerializer.Deserialize<EmulatorProfile[]>(json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void SaveEmulatorProfiles(EmulatorProfile[] profiles) =>
        SaveSetting("emulator_profiles", JsonSerializer.Serialize(profiles));

    public string[] ReadConsolePlatforms()
    {
        string[] registered = [];
        try
        {
            if (ReadSetting("console_platforms") is { } json)
                registered = JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
        }
        return registered.Concat(ReadEmulatorProfiles().Select(profile => profile.Platform))
            .Where(platform => !string.IsNullOrWhiteSpace(platform))
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public void SaveConsolePlatforms(string[] platforms) =>
        SaveSetting("console_platforms", JsonSerializer.Serialize(platforms));

    public int ImportEmulatedGames(EmulatorProfile profile, IEnumerable<string> files)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO games (id, title, platform, initials, color, description, is_favorite, source, external_id,
                               metadata_overrides, metadata_edited)
            VALUES ($id, $title, $platform, $initials, '#254761', '', 0, 'emulator', $external, $metadata, 1)
            ON CONFLICT(source, external_id) WHERE source IS NOT NULL AND external_id IS NOT NULL DO NOTHING
            """;
        command.Parameters.AddWithValue("$platform", profile.Platform);
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var title = command.Parameters.Add("$title", SqliteType.Text);
        var initials = command.Parameters.Add("$initials", SqliteType.Text);
        var external = command.Parameters.Add("$external", SqliteType.Text);
        var metadata = command.Parameters.Add("$metadata", SqliteType.Text);
        var added = 0;
        foreach (var file in files)
        {
            var key = EmulatorProfile.GameId(file);
            var gameTitle = EmulatorProfile.LookupTitle(Path.GetFileNameWithoutExtension(file).Trim());
            if (gameTitle.Length == 0)
                gameTitle = Path.GetFileName(file);
            id.Value = $"emulator:{key}";
            external.Value = key;
            title.Value = gameTitle;
            initials.Value = string.Concat(gameTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2)
                .Select(word => StringInfo.GetNextTextElement(word))).ToUpperInvariant();
            metadata.Value = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["Executable"] = profile.Executable,
                ["Arguments"] = profile.Arguments,
                ["RomPath"] = file
            });
            added += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return added;
    }

    public int? ReadSteamPlaytime(uint appId) =>
        int.TryParse(ReadSetting($"steam_playtime:{appId.ToString(CultureInfo.InvariantCulture)}"),
            NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ? minutes : null;

    public void SaveSteamPlaytimes(IEnumerable<SteamGame> games, CancellationToken token)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = CreateSteamPlaytimeCommand(connection, transaction);
        foreach (var game in games)
        {
            token.ThrowIfCancellationRequested();
            StoreSteamPlaytime(command, game);
        }
        transaction.Commit();
    }

    private static SqliteCommand CreateSteamPlaytimeCommand(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO app_settings (key, value) VALUES ($key, $minutes)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        command.Parameters.Add("$key", SqliteType.Text);
        command.Parameters.Add("$minutes", SqliteType.Integer);
        return command;
    }

    private static void StoreSteamPlaytime(SqliteCommand command, SteamGame game)
    {
        if (game.PlaytimeMinutes is not int minutes)
            return;
        command.Parameters["$key"].Value = $"steam_playtime:{game.AppId.ToString(CultureInfo.InvariantCulture)}";
        command.Parameters["$minutes"].Value = minutes;
        command.ExecuteNonQuery();
    }

    private static string SteamAchievementsPrefix(ulong account) =>
        $"steam_achievements:{account.ToString(CultureInfo.InvariantCulture)}:";

    public SteamAchievementCheck? ReadSteamAchievements(ulong account, uint appId) =>
        ReadSetting(SteamAchievementsPrefix(account) + appId.ToString(CultureInfo.InvariantCulture)) is { } json
            ? JsonSerializer.Deserialize<SteamAchievementCheck>(json) : null;

    public IReadOnlyDictionary<uint, SteamAchievementCheck> ReadSteamAchievementChecks(ulong account)
    {
        var prefix = SteamAchievementsPrefix(account);
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM app_settings WHERE key GLOB $prefix";
        command.Parameters.AddWithValue("$prefix", prefix + "*");
        using var reader = command.ExecuteReader();
        var result = new Dictionary<uint, SteamAchievementCheck>();
        while (reader.Read())
        {
            if (uint.TryParse(reader.GetString(0).AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) &&
                JsonSerializer.Deserialize<SteamAchievementCheck>(reader.GetString(1)) is { } check)
                result[appId] = check;
        }
        return result;
    }

    public void SaveSteamAchievements(ulong account, uint appId, SteamAchievementCheck value) =>
        SaveSetting(SteamAchievementsPrefix(account) + appId.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(value));

    public string[] MarkTestedFromSteamAchievements(ulong account)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE games SET progress = $tested
            WHERE source = 'steam' AND external_id IS NOT NULL AND COALESCE(progress, '') = ''
                AND EXISTS (SELECT 1 FROM app_settings WHERE key = $setting AND value = 'enabled')
                AND EXISTS (
                    SELECT 1 FROM app_settings WHERE key = $prefix || games.external_id
                        AND CASE WHEN json_valid(value) THEN
                            CASE WHEN json_type(value, '$.Unlocked') = 'integer' THEN json_extract(value, '$.Unlocked') ELSE 0 END
                            ELSE 0 END >= 1
                )
            RETURNING id
            """;
        command.Parameters.AddWithValue("$tested", TestedProgress);
        command.Parameters.AddWithValue("$setting", AutoTestedSetting);
        command.Parameters.AddWithValue("$prefix", SteamAchievementsPrefix(account));
        using var reader = command.ExecuteReader();
        var updated = new List<string>();
        while (reader.Read())
            updated.Add(reader.GetString(0));
        return updated.ToArray();
    }

    public (string Id, uint AppId, string? CoverFile, bool CanDownloadCover)[] SteamStoreCandidates(string? gameId, bool onlyUncovered = false)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, external_id, cover_file,
                   cover_override = 0 AND (store_profile IS NULL OR store_checked_at IS NULL OR
                       (cover_file IS NULL AND store_checked_at <= datetime('now', '-7 days'))) FROM games
            WHERE source = 'steam' AND external_id IS NOT NULL AND ($id IS NULL OR id = $id)
                AND (store_profile IS NULL OR ($id IS NOT NULL AND {LegacySteamMetadata}) OR (cover_override = 0 AND
                    (store_checked_at IS NULL OR (cover_file IS NULL AND store_checked_at <= datetime('now', '-7 days')))))
                AND ($uncovered = 0 OR {UncoveredProfiles} OR ($id IS NOT NULL AND {LegacySteamMetadata}) OR (cover_file IS NULL AND cover_override = 0))
            ORDER BY store_checked_at, rowid
            """;
        command.Parameters.AddWithValue("$id", (object?)gameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$uncovered", onlyUncovered);
        using var reader = command.ExecuteReader();
        var games = new List<(string, uint, string?, bool)>();
        while (reader.Read())
            if (uint.TryParse(reader.GetString(1), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId != 0)
                games.Add((reader.GetString(0), appId, ReadOptional(reader, 2), reader.GetBoolean(3)));

        return games.ToArray();
    }

    public bool SaveStoreDetails(string id, StoreDetails? details, string? coverFile)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE games SET description = CASE WHEN json_type(metadata_overrides, '$.Description') IS NULL THEN COALESCE($description, description) ELSE description END,
                release_date = CASE WHEN json_type(metadata_overrides, '$.ReleaseDate') IS NULL THEN COALESCE($date, release_date) ELSE release_date END,
                developer = CASE WHEN json_type(metadata_overrides, '$.Developer') IS NULL THEN COALESCE($developer, developer) ELSE developer END,
                publisher = CASE WHEN json_type(metadata_overrides, '$.Publisher') IS NULL THEN COALESCE($publisher, publisher) ELSE publisher END,
                genres = CASE WHEN json_type(metadata_overrides, '$.Genres') IS NULL THEN COALESCE($genres, genres) ELSE genres END,
                cover_file = CASE WHEN cover_override = 0 THEN COALESCE($cover, cover_file) ELSE cover_file END,
                store_profile = CASE WHEN $profile <> 'null' THEN $profile WHEN {LegacySteamMetadata}
                    THEN json_set(store_profile, '$.Fields', json_object()) ELSE COALESCE(store_profile, $profile) END,
                store_checked_at = CASE WHEN {LegacySteamMetadata} AND store_checked_at > datetime('now', '-7 days')
                    THEN store_checked_at ELSE CURRENT_TIMESTAMP END
            WHERE id = $id AND source = 'steam'
                AND (store_profile IS NULL OR {LegacySteamMetadata} OR (cover_override = 0 AND
                    (store_checked_at IS NULL OR (cover_file IS NULL AND store_checked_at <= datetime('now', '-7 days')))))
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$description", (object?)details?.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$date",
            (object?)details?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$developer", (object?)details?.Developer ?? DBNull.Value);
        command.Parameters.AddWithValue("$publisher", (object?)details?.Publisher ?? DBNull.Value);
        command.Parameters.AddWithValue("$genres", (object?)details?.Genres ?? DBNull.Value);
        command.Parameters.AddWithValue("$cover", (object?)coverFile ?? DBNull.Value);
        command.Parameters.AddWithValue("$profile", JsonSerializer.Serialize(details?.Profile));
        return command.ExecuteNonQuery() == 1;
    }

    public CommunityGame[] CommunityCandidates(string? gameId, bool onlyUncovered = false) => ProfileCandidates(gameId, "community_profile", onlyUncovered);

    public CommunityGame[] IgdbCandidates(string? gameId, bool onlyUncovered = false) => ProfileCandidates(gameId, "igdb_profile", onlyUncovered);

    private CommunityGame[] ProfileCandidates(string? gameId, string column, bool onlyUncovered)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, title, source, external_id, platform FROM games
            WHERE ({column} IS NULL OR ($id IS NOT NULL AND $providesCover AND {LegacyIgdbMetadata})) AND ($id IS NULL OR id = $id)
                AND ($uncovered = 0 OR {UncoveredProfiles} OR ($id IS NOT NULL AND $providesCover AND {LegacyIgdbMetadata})
                    OR (cover_file IS NULL AND cover_override = 0 AND $providesCover))
            ORDER BY rowid
            """;
        command.Parameters.AddWithValue("$id", (object?)gameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$uncovered", onlyUncovered);
        command.Parameters.AddWithValue("$providesCover", column == "igdb_profile");
        using var reader = command.ExecuteReader();
        var games = new List<CommunityGame>();
        while (reader.Read())
        {
            uint? appId = ReadOptional(reader, 2) == "steam" &&
                uint.TryParse(ReadOptional(reader, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                id != 0 ? id : null;
            var title = reader.GetString(1);
            var platform = reader.GetString(4);
            if (appId is null && (ReadOptional(reader, 2) is "emulator" or "emulation" || EmulatorProfile.IsSwitch2(platform)))
                title = EmulatorProfile.LookupTitle(title);
            games.Add(new(reader.GetString(0), appId, title, platform));
        }

        return games.ToArray();
    }

    public bool SaveCommunityProfile(string id, StoreProfile? profile) =>
        SaveExtraProfile(id, profile, "community_profile");

    public bool SaveIgdbProfile(string id, StoreProfile? profile) =>
        SaveExtraProfile(id, profile, "igdb_profile");

    private bool SaveExtraProfile(string id, StoreProfile? profile, string column)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = column == "igdb_profile" ? $$"""
            UPDATE games SET igdb_profile = CASE WHEN $profile <> 'null' THEN $profile WHEN {{LegacyIgdbMetadata}}
                THEN json_set(igdb_profile, '$.Fields', json('{}')) ELSE $profile END
            WHERE id = $id AND (igdb_profile IS NULL OR {{LegacyIgdbMetadata}})
            """ : "UPDATE games SET community_profile = $profile WHERE id = $id AND community_profile IS NULL";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$profile", JsonSerializer.Serialize(profile));
        return command.ExecuteNonQuery() == 1;
    }

    private const string UncoveredProfiles =
        "COALESCE(NULLIF(store_profile, 'null'), NULLIF(community_profile, 'null'), NULLIF(igdb_profile, 'null')) IS NULL";

    private const string LegacySteamMetadata =
        "(json_type(store_profile) = 'object' AND COALESCE(json_type(store_profile, '$.Fields'), 'null') = 'null')";
    private const string LegacyIgdbMetadata =
        "(json_type(igdb_profile) = 'object' AND COALESCE(json_type(igdb_profile, '$.Fields'), 'null') = 'null')";

    public bool HasLegacyMetadataProfile(string id)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT EXISTS(SELECT 1 FROM games WHERE id = $id AND ({LegacySteamMetadata} OR {LegacyIgdbMetadata}))";
        command.Parameters.AddWithValue("$id", id);
        return (long)command.ExecuteScalar()! != 0;
    }

    public int CountGamesWithoutProfiles(string? gameId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM games WHERE ($id IS NULL OR id = $id) AND {UncoveredProfiles}";
        command.Parameters.AddWithValue("$id", (object?)gameId ?? DBNull.Value);
        return (int)(long)command.ExecuteScalar()!;
    }

    public DetailsUpdateOptions ReadDetailsOptions()
    {
        var stored = ReadSetting("details_options");
        if (stored is not null && JsonSerializer.Deserialize<DetailsUpdateOptions>(stored) is { } options)
            return DetailsUpdateOptions.Normalize(options.Order, options.AutomaticFallback);

        return DetailsUpdateOptions.Normalize([ReadSetting("details_provider") ?? "IGDB"], true);
    }

    public LibraryViewOptions ReadViewOptions()
    {
        var sort = Enum.TryParse<LibrarySort>(ReadSetting("library_sort"), out var savedSort) &&
            LibraryViewOptions.SortChoices.ContainsKey(savedSort) ? savedSort : LibrarySort.Title;
        var size = double.TryParse(ReadSetting("library_cover_size"), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var stored) && double.IsFinite(stored)
            ? Math.Clamp(stored, LibraryViewOptions.MinimumCoverSize, LibraryViewOptions.MaximumCoverSize)
            : LibraryViewOptions.DefaultCoverSize;
        CoverInformation? information = null;
        try
        {
            if (ReadSetting("library_cover_information") is { } json)
                information = JsonSerializer.Deserialize<CoverInformation>(json);
        }
        catch (JsonException)
        {
        }
        return new(sort, size, information, ReadSetting("library_cover_shape") == "square",
            ReadSetting("library_sidebar") != "hidden", ReadSetting("library_selection_details") != "hidden",
            ReadSetting("library_selection_screenshots") != "hidden", ReadSetting(AutoTestedSetting) == "enabled");
    }

    public void SaveCoverSize(double size) =>
        SaveSetting("library_cover_size", size.ToString("G", CultureInfo.InvariantCulture));

    public void SaveLibrarySort(LibrarySort sort) =>
        SaveSetting("library_sort", sort.ToString());

    public void SaveLibraryOptions(DetailsUpdateOptions details, LibraryViewOptions view)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_settings (key, value) VALUES
                ('details_options', $details), ('library_sort', $sort), ('library_cover_size', $size),
                ('library_cover_information', $information), ('library_cover_shape', $shape), ('library_sidebar', $sidebar),
                ('library_selection_details', $selectionDetails), ('library_selection_screenshots', $selectionScreenshots),
                ($autoTestedSetting, $autoTested)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        command.Parameters.AddWithValue("$details", JsonSerializer.Serialize(details));
        command.Parameters.AddWithValue("$sort", view.Sort.ToString());
        command.Parameters.AddWithValue("$size", view.CoverSize.ToString("G", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$information", JsonSerializer.Serialize(view.Information));
        command.Parameters.AddWithValue("$shape", view.SquareCovers ? "square" : "rectangle");
        command.Parameters.AddWithValue("$sidebar", view.ShowSidebar ? "visible" : "hidden");
        command.Parameters.AddWithValue("$selectionDetails", view.ShowSelectionDetails ? "visible" : "hidden");
        command.Parameters.AddWithValue("$selectionScreenshots", view.ShowSelectionScreenshots ? "visible" : "hidden");
        command.Parameters.AddWithValue("$autoTestedSetting", AutoTestedSetting);
        command.Parameters.AddWithValue("$autoTested", view.MarkTestedFromSteamAchievements ? "enabled" : "disabled");
        command.ExecuteNonQuery();
    }

    public DateTimeOffset? ReadProviderRetry(string provider) =>
        DateTimeOffset.TryParseExact(ReadSetting($"provider_retry_{provider}"), "O", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var retry) ? retry : null;

    public void SaveProviderRetry(string provider, DateTimeOffset retryAt) =>
        SaveSetting($"provider_retry_{provider}", retryAt.ToString("O", CultureInfo.InvariantCulture));

    public LibraryNavigationState ReadLibraryNavigation()
    {
        try
        {
            if (ReadSetting("library_navigation") is { } json)
                return JsonSerializer.Deserialize<LibraryNavigationState>(json) ?? LibraryNavigationState.Empty;
        }
        catch (JsonException)
        {
        }
        return LibraryNavigationState.Empty;
    }

    public void SaveLibraryNavigation(LibraryNavigationState state) =>
        SaveSetting("library_navigation", JsonSerializer.Serialize(state));

    private string? ReadSetting(string key)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private void SaveSetting(string key, string value)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    public (StoreProfile? Steam, StoreProfile? Community, StoreProfile? Igdb) ReadProfiles(string id)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT store_profile, community_profile, igdb_profile FROM games WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (ReadProfile(reader, 0), ReadProfile(reader, 1), ReadProfile(reader, 2)) : (null, null, null);
    }

    private static StoreProfile? ReadProfile(SqliteDataReader reader, int column)
    {
        return reader.IsDBNull(column) ? null : JsonSerializer.Deserialize<StoreProfile>(reader.GetString(column));
    }

    public (string Id, string? File, string? IgdbUrl)[] AutoCoverCandidates(string? gameId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, cover_file, (
                SELECT json_extract(media.value, '$.Items[0].Url') FROM json_each(games.igdb_profile, '$.Media') AS media
                WHERE json_extract(media.value, '$.Title') = 'Capa' LIMIT 1
            )
            FROM games WHERE cover_override = 0 AND ($id IS NULL OR id = $id)
            """;
        command.Parameters.AddWithValue("$id", (object?)gameId ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var games = new List<(string, string?, string?)>();
        while (reader.Read())
            games.Add((reader.GetString(0), ReadOptional(reader, 1), ReadOptional(reader, 2)));
        return games.ToArray();
    }

    public bool ReplaceAutoCover(string id, string? previous, string? filename)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE games SET cover_file = $cover,
                store_checked_at = CASE WHEN $cover IS NULL THEN NULL ELSE store_checked_at END
            WHERE id = $id AND cover_override = 0 AND cover_file IS $previous
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$previous", (object?)previous ?? DBNull.Value);
        command.Parameters.AddWithValue("$cover", (object?)filename ?? DBNull.Value);
        return command.ExecuteNonQuery() == 1;
    }

    public bool HasMissingCoverCandidates(string? gameId)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM games WHERE ($id IS NULL OR id = $id) AND cover_override = 0
                AND cover_file IS NULL AND (igdb_profile IS NULL OR
                    (source = 'steam' AND external_id IS NOT NULL AND
                     (store_checked_at IS NULL OR store_checked_at <= datetime('now', '-7 days')))))
            """;
        command.Parameters.AddWithValue("$id", (object?)gameId ?? DBNull.Value);
        return (long)command.ExecuteScalar()! != 0;
    }

    public void SetHidden(string id, bool value) =>
        Update("UPDATE games SET is_hidden = $value WHERE id = $id", id, value);

    public bool DeleteManualGame(string id)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM games WHERE id = $id AND (source IS NULL OR source IN ('manual', 'emulator', 'emulation'))
            """;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public void SaveFavorite(string id, bool value) =>
        Update("UPDATE games SET is_favorite = $value WHERE id = $id", id, value);

    public void SaveProgress(string id, string value) =>
        Update("UPDATE games SET progress = $value WHERE id = $id", id, value);

    public void UpdateSelectedGames(IEnumerable<string> ids, bool? favorite, string? progress, bool? hidden)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE games SET is_favorite = COALESCE($favorite, is_favorite),
                progress = COALESCE($progress, progress), is_hidden = COALESCE($hidden, is_hidden)
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$favorite", (object?)favorite ?? DBNull.Value);
        command.Parameters.AddWithValue("$progress", (object?)progress ?? DBNull.Value);
        command.Parameters.AddWithValue("$hidden", (object?)hidden ?? DBNull.Value);
        var id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var gameId in ids)
        {
            id.Value = gameId;
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidDataException("Jogo ausente no banco.");
        }

        transaction.Commit();
    }

    public void SaveDetails(Game game, IReadOnlyDictionary<string, string?> changes, bool coverChanged)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE games SET
                title = CASE WHEN json_type($changes, '$.Title') IS NULL THEN title ELSE $title END,
                platform = CASE WHEN json_type($changes, '$.Platform') IS NULL THEN platform ELSE $platform END,
                description = CASE WHEN json_type($changes, '$.Description') IS NULL THEN description ELSE $description END,
                cover_override = CASE WHEN $coverChanged THEN 1 ELSE cover_override END,
                cover_file = CASE WHEN $coverChanged THEN $cover ELSE cover_file END,
                release_date = CASE WHEN json_type($changes, '$.ReleaseDate') IS NULL THEN release_date ELSE $date END,
                developer = CASE WHEN json_type($changes, '$.Developer') IS NULL THEN developer ELSE $developer END,
                publisher = CASE WHEN json_type($changes, '$.Publisher') IS NULL THEN publisher ELSE $publisher END,
                genres = CASE WHEN json_type($changes, '$.Genres') IS NULL THEN genres ELSE $genres END,
                is_favorite = CASE WHEN json_type($changes, '$.Favorite') IS NULL THEN is_favorite ELSE $favorite END,
                progress = CASE WHEN json_type($changes, '$.Progress') IS NULL THEN progress ELSE $progress END,
                is_hidden = CASE WHEN json_type($changes, '$.Hidden') IS NULL THEN is_hidden ELSE $hidden END,
                metadata_edited = CASE WHEN $overrides <> '{}' OR $coverChanged THEN 1 ELSE metadata_edited END,
                metadata_overrides = $overrides, modified_at = CURRENT_TIMESTAMP,
                community_profile = CASE WHEN (title <> $title OR platform <> $platform) AND (source IS NOT 'steam' OR external_id IS NULL) AND community_profile = 'null'
                    THEN NULL ELSE community_profile END,
                igdb_profile = CASE WHEN (title <> $title OR platform <> $platform) AND (source IS NOT 'steam' OR external_id IS NULL) AND igdb_profile = 'null'
                    THEN NULL ELSE igdb_profile END
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", game.Id);
        command.Parameters.AddWithValue("$title", game.Title);
        command.Parameters.AddWithValue("$platform", game.Platform);
        command.Parameters.AddWithValue("$coverChanged", coverChanged);
        command.Parameters.AddWithValue("$description", game.Description ?? "");
        command.Parameters.AddWithValue("$cover", (object?)game.CoverFile ?? DBNull.Value);
        command.Parameters.AddWithValue("$date",
            (object?)game.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$developer", (object?)game.Developer ?? DBNull.Value);
        command.Parameters.AddWithValue("$publisher", (object?)game.Publisher ?? DBNull.Value);
        command.Parameters.AddWithValue("$genres", (object?)game.Genres ?? DBNull.Value);
        command.Parameters.AddWithValue("$changes", JsonSerializer.Serialize(changes));
        command.Parameters.AddWithValue("$overrides", JsonSerializer.Serialize(game.Overrides));
        command.Parameters.AddWithValue("$favorite", game.IsFavorite);
        command.Parameters.AddWithValue("$progress", (object?)game.Progress ?? DBNull.Value);
        command.Parameters.AddWithValue("$hidden", game.IsHidden);

        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("Jogo ausente no banco.");
    }

    private void Update(string sql, string id, object value)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$value", value);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("Jogo ausente no banco.");
    }

    private SqliteConnection CreateConnection()
    {
        var options = new SqliteConnectionStringBuilder { DataSource = Path.Combine(DataDirectory, "gamehub.db") };
        return new SqliteConnection(options.ConnectionString);
    }

    private void Import(SqliteConnection connection, SqliteTransaction transaction, Game[] seed)
    {
        var favorites = ReadLegacy(Path.Combine(DataDirectory, "favorites.txt"), File.ReadAllLines)
            ?.ToHashSet(StringComparer.Ordinal);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE games (
                id TEXT PRIMARY KEY NOT NULL,
                title TEXT NOT NULL,
                platform TEXT NOT NULL,
                initials TEXT NOT NULL,
                color TEXT NOT NULL,
                description TEXT NOT NULL,
                is_favorite INTEGER NOT NULL CHECK (is_favorite IN (0, 1)),
                progress TEXT
            );
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT INTO games (id, title, platform, initials, color, description, is_favorite, progress)
            VALUES ($id, $title, $platform, $initials, $color, $description, $favorite, $progress)
            """;
        foreach (var game in seed)
        {
            var legacyId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(game.Title)));
            var progress = ReadLegacy(Path.Combine(DataDirectory, "progress", legacyId + ".txt"), File.ReadAllText);
            command.Parameters.AddWithValue("$id", game.Id);
            command.Parameters.AddWithValue("$title", game.Title);
            command.Parameters.AddWithValue("$platform", game.Platform);
            command.Parameters.AddWithValue("$initials", game.Initials);
            command.Parameters.AddWithValue("$color", game.Color);
            command.Parameters.AddWithValue("$description", game.Description ?? "");
            command.Parameters.AddWithValue("$favorite", favorites?.Contains(game.Title) ?? game.IsFavoriteByDefault);
            command.Parameters.AddWithValue("$progress", progress is not null && ProgressOptions.Contains(progress)
                ? progress : DBNull.Value);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }
    }

    private static string? ReadOptional(SqliteDataReader reader, int position) =>
        reader.IsDBNull(position) ? null : reader.GetString(position);

    private static void UpgradeMetadata(SqliteConnection connection, SqliteTransaction transaction, Game[] seed)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE games ADD COLUMN cover_file TEXT;
            ALTER TABLE games ADD COLUMN release_date TEXT;
            ALTER TABLE games ADD COLUMN developer TEXT;
            ALTER TABLE games ADD COLUMN publisher TEXT;
            ALTER TABLE games ADD COLUMN genres TEXT;
            ALTER TABLE games ADD COLUMN source TEXT;
            ALTER TABLE games ADD COLUMN external_id TEXT;
            CREATE UNIQUE INDEX games_source_external_id ON games(source, external_id)
                WHERE source IS NOT NULL AND external_id IS NOT NULL;
            """;
        command.ExecuteNonQuery();

        command.CommandText = """
            UPDATE games SET cover_file = $cover, release_date = $date, developer = $developer,
                publisher = $publisher, genres = $genres, source = $source, external_id = $external
            WHERE id = $id
            """;
        foreach (var game in seed)
        {
            command.Parameters.AddWithValue("$id", game.Id);
            command.Parameters.AddWithValue("$cover", (object?)game.CoverFile ?? DBNull.Value);
            command.Parameters.AddWithValue("$date",
                (object?)game.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? DBNull.Value);
            command.Parameters.AddWithValue("$developer", (object?)game.Developer ?? DBNull.Value);
            command.Parameters.AddWithValue("$publisher", (object?)game.Publisher ?? DBNull.Value);
            command.Parameters.AddWithValue("$genres", (object?)game.Genres ?? DBNull.Value);
            command.Parameters.AddWithValue("$source", (object?)game.Source ?? DBNull.Value);
            command.Parameters.AddWithValue("$external", (object?)game.ExternalId ?? DBNull.Value);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }

        command.CommandText = "PRAGMA user_version = 2";
        command.ExecuteNonQuery();
    }

    private static T? ReadLegacy<T>(string path, Func<string, T> read) where T : class
    {
        try
        {
            return read(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
