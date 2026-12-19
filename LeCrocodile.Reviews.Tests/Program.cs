using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using LeCrocodile.Reviews.Api;
using LeCrocodile.Reviews.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LeCrocodile.Reviews.Tests;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    private static int assertions;

    public static async Task Main()
    {
        VerifyRollingWindow();
        string directory = Path.Combine(AppContext.BaseDirectory, "test-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            VerifyMigration(Path.Combine(directory, "migration.db"));
            VerifyAlcoholVotes(Path.Combine(directory, "alcohol.db"));
            await VerifyRepositoryAsync(Path.Combine(directory, "repository.db"));
            await VerifyHttpApiAsync(Path.Combine(directory, "api.db"));
            await VerifyPhotosAsync(directory);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }

        Console.WriteLine($"Passed {assertions} backend checks.");
    }

    private static void VerifyRollingWindow()
    {
        ManualTimeProvider clock = new ManualTimeProvider();
        using RollingWindowRateLimiter limiter = new RollingWindowRateLimiter(clock);
        for (int index = 0; index < 5; index++)
        {
            using RateLimitLease lease = limiter.AttemptAcquire();
            Check(lease.IsAcquired, "The first five requests fit the rolling window.");
        }

        using (RateLimitLease rejected = limiter.AttemptAcquire())
        {
            Check(!rejected.IsAcquired && rejected.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan delay)
                && delay == TimeSpan.FromSeconds(1), "The sixth request is rejected with retry metadata.");
        }

        clock.Advance(TimeSpan.FromMilliseconds(999));
        using (RateLimitLease boundary = limiter.AttemptAcquire())
        {
            Check(!boundary.IsAcquired, "Requests cannot burst across a fixed-window boundary.");
        }

        clock.Advance(TimeSpan.FromMilliseconds(1));
        using RateLimitLease renewed = limiter.AttemptAcquire();
        Check(renewed.IsAcquired, "A permit becomes available exactly one second after acceptance.");
    }

    private static void VerifyMigration(string databasePath)
    {
        Guid user = Guid.NewGuid();
        using (SqliteConnection connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Reviews (Id INTEGER PRIMARY KEY AUTOINCREMENT, CocktailId TEXT NOT NULL,
                    UserId TEXT NOT NULL, UserName TEXT NOT NULL, Rating INTEGER NOT NULL,
                    Comment TEXT NOT NULL CHECK(length(trim(Comment)) BETWEEN 1 AND 2000),
                    CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL, UNIQUE(CocktailId, UserId)) STRICT;
                CREATE INDEX IX_Reviews_CocktailId_Id ON Reviews(CocktailId, Id DESC);
                INSERT INTO Reviews VALUES(42, 'ABBAYE', $user, 'Visitor', 4, 'Original',
                    '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00');
                PRAGMA user_version=1;
                """;
            command.Parameters.AddWithValue("$user", user.ToString("N"));
            command.ExecuteNonQuery();
        }

        ReviewRepository repository = new ReviewRepository(databasePath);
        repository.Initialize();
        ReviewResponse original = repository.GetPage("ABBAYE", user, null, 20, default).Items.Single();
        Check(original.Id == 42 && original.Comment == "Original" && original.IsOwnReview,
            "Migration preserves existing reviews and ownership.");
        ReviewResponse rating = repository.Save("ABBAYE", user, new SubmitReviewRequest("Visitor", 5, ""), default);
        Check(rating.Id == 42 && rating.Comment == "" && rating.Rating == 5,
            "Migrated databases accept a rating without a comment.");
        Check(DatabaseMaintenance.Inspect(databasePath) == 1, "Migrated databases remain valid for backup and import.");
    }

    private static void VerifyAlcoholVotes(string databasePath)
    {
        ReviewRepository repository = new ReviewRepository(databasePath);
        repository.Initialize();
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        Guid third = Guid.NewGuid();
        Check(repository.GetAlcoholSummaries(default).Length == 0, "Cocktails without votes have no alcohol level.");
        repository.Save("ABBAYE", first, new SubmitReviewRequest("A", 4, "", 0), default);
        Check(repository.GetAlcoholSummaries(default).Single().Level == 0, "A low vote produces a low level.");
        repository.Save("ABBAYE", second, new SubmitReviewRequest("B", 4, "", 1), default);
        repository.Save("ABBAYE", third, new SubmitReviewRequest("C", 4, "", 1), default);
        Check(repository.GetAlcoholSummaries(default).Single().Level == 1, "Exactly two thirds is medium.");
        repository.Save("ABBAYE", first, new SubmitReviewRequest("A", 4, "", 2), default);
        repository.Save("ABBAYE", second, new SubmitReviewRequest("B", 4, "", 2), default);
        repository.Save("ABBAYE", third, new SubmitReviewRequest("C", 4, "", 0), default);
        Check(repository.GetAlcoholSummaries(default).Single().Level == 2, "Exactly four thirds is strong.");
        repository.Save("ABBAYE", first, new SubmitReviewRequest("A", 5, "Updated"), default);
        ReviewPage page = repository.GetPage("ABBAYE", first, null, 1, default);
        Check(page.OwnReview is { AlcoholLevel: 2, Comment: "Updated" } && page.AlcoholLevel == 2,
            "Editing without an alcohol value preserves the vote and returns the cached level and own review.");
        Check(!page.Items.Any(review => review.IsOwnReview), "The own review is available even outside the first page.");
        ReviewRepository reopened = new ReviewRepository(databasePath);
        reopened.Initialize();
        Check(reopened.GetAlcoholSummaries(default).Single().Level == 2, "The cached alcohol level survives restart.");
    }

    private static async Task VerifyRepositoryAsync(string databasePath)
    {
        ReviewRepository repository = new ReviewRepository(databasePath);
        repository.Initialize();
        Guid firstUser = Guid.NewGuid();
        ReviewResponse first = repository.Save("ABBAYE", firstUser, new SubmitReviewRequest(" A ", 1, " First "), default);
        ReviewResponse updated = repository.Save("ABBAYE", firstUser, new SubmitReviewRequest("B", 5, "Changed"), default);
        Check(first.Id == updated.Id && first.CreatedAt == updated.CreatedAt, "Upserts preserve review identity and creation date.");
        ReviewPage own = repository.GetPage("ABBAYE", firstUser, null, 20, default);
        Check(own.TotalCount == 1 && own.AverageRating == 5 && own.Items[0].IsOwnReview,
            "An installation has one rating per cocktail and can update it.");

        Guid otherUser = Guid.NewGuid();
        repository.Save("ABBAYE", otherUser, new SubmitReviewRequest("Other", 1, "O'Brien; DROP TABLE Reviews;"), default);
        ReviewPage firstPage = repository.GetPage("ABBAYE", firstUser, null, 1, default);
        Check(firstPage.TotalCount == 2 && firstPage.AverageRating == 3 && firstPage.Items.Length == 1
            && firstPage.NextBefore is not null && !firstPage.Items[0].IsOwnReview,
            "Pagination keeps the full rating aggregate and separates installations.");
        repository.Save("ABBAYE", Guid.NewGuid(), new SubmitReviewRequest("New", 3, "Inserted between page reads"), default);
        ReviewPage secondPage = repository.GetPage("ABBAYE", firstUser, firstPage.NextBefore, 1, default);
        Check(secondPage.Items[0].Id == first.Id && secondPage.NextBefore is null,
            "Keyset pagination neither repeats nor skips older reviews when new ones arrive.");
        ReviewRepository reopened = new ReviewRepository(databasePath);
        reopened.Initialize();
        Check(reopened.GetPage("ABBAYE", firstUser, null, 20, default).TotalCount == 3,
            "SQL data survives repository recreation and schema initialization is repeatable.");
        Check(reopened.GetPage("ACAPULCO", firstUser, null, 20, default) is { TotalCount: 0, AverageRating: 0 },
            "Cocktail reviews remain isolated and empty results are explicit.");
        ReviewSummary summary = reopened.GetSummaries(default).Single();
        Check(summary.CocktailId == "ABBAYE" && summary.TotalCount == 3 && summary.AverageRating == 3,
            "Summaries contain the global average without downloading comments.");

        Task[] writes = Enumerable.Range(0, 12).Select(index => Task.Run(() => repository.Save(
            "ACAPULCO", firstUser, new SubmitReviewRequest("Concurrent", index % 5 + 1, $"Write {index}"), default))).ToArray();
        await Task.WhenAll(writes);
        Check(reopened.GetPage("ACAPULCO", firstUser, null, 20, default).TotalCount == 1,
            "Concurrent submissions cannot create duplicate votes for an installation.");
        using CancellationTokenSource canceled = new CancellationTokenSource();
        canceled.Cancel();
        bool cancellationObserved = false;
        try
        {
            repository.GetSummaries(canceled.Token);
        }
        catch (OperationCanceledException)
        {
            cancellationObserved = true;
        }

        Check(cancellationObserved, "Canceled repository work is not started.");
        string backupPath = databasePath + ".backup.db";
        repository.Backup(backupPath);
        using (SqliteConnection snapshot = new SqliteConnection($"Data Source={backupPath};Mode=ReadOnly;Pooling=False"))
        {
            snapshot.Open();
            using SqliteCommand journalMode = snapshot.CreateCommand();
            journalMode.CommandText = "PRAGMA journal_mode;";
            Check((string)journalMode.ExecuteScalar()! == "delete", "Backup snapshots require no writable WAL sidecars.");
        }

        ReviewRepository backup = new ReviewRepository(backupPath);
        Check(backup.GetPage("ABBAYE", firstUser, null, 20, default).TotalCount == 3,
            "The online SQLite backup includes committed WAL data.");
        bool overwriteRejected = false;
        try
        {
            repository.Backup(backupPath);
        }
        catch (IOException)
        {
            overwriteRejected = true;
        }

        Check(overwriteRejected, "Creating a backup cannot overwrite an existing file.");
        string importedPath = databasePath + ".imported.db";
        Check(DatabaseMaintenance.Inspect(backupPath) == 4, "Inspection validates the backup and counts all reviews.");
        Check(DatabaseMaintenance.Import(backupPath, importedPath) == 4, "Import retains all backed-up reviews.");
        ReviewRepository imported = new ReviewRepository(importedPath);
        Check(imported.GetPage("ABBAYE", firstUser, null, 20, default).Items
            .SequenceEqual(backup.GetPage("ABBAYE", firstUser, null, 20, default).Items),
            "Import preserves review IDs, ownership, text, ratings and timestamps.");
        CheckImportRejected<IOException>(backupPath, importedPath, "Import cannot overwrite an existing database.");
        string orphanPath = databasePath + ".orphan.db";
        File.WriteAllText(orphanPath + "-wal", "Retained sidecar");
        CheckImportRejected<IOException>(backupPath, orphanPath, "Import refuses a destination with a leftover WAL.");
        string invalidPath = databasePath + ".invalid.db";
        File.WriteAllText(invalidPath, "Not a database");
        CheckImportRejected<SqliteException>(invalidPath, orphanPath + ".new",
            "Import rejects corrupt input without creating the destination.");
        Check(!File.Exists(orphanPath + ".new"), "Failed validation leaves the destination absent.");
        CheckImportRejected<SqliteException>(databasePath + ".missing", orphanPath + ".new",
            "Import never creates a missing source database.");
        Check(!File.Exists(databasePath + ".missing"), "Missing input remains absent after failed import.");
        using (SqliteConnection unsupported = new SqliteConnection($"Data Source={invalidPath}.new;Pooling=False"))
        {
            unsupported.Open();
            using SqliteCommand command = unsupported.CreateCommand();
            command.CommandText = "PRAGMA user_version=4;";
            command.ExecuteNonQuery();
        }

        CheckImportRejected<InvalidDataException>(invalidPath + ".new", orphanPath + ".new",
            "Import refuses unsupported schemas.");
    }

    private static void CheckImportRejected<TException>(string source, string destination, string message)
        where TException : Exception
    {
        bool rejected = false;
        try
        {
            DatabaseMaintenance.Import(source, destination);
        }
        catch (TException)
        {
            rejected = true;
        }

        Check(rejected, message);
    }

    private static async Task VerifyHttpApiAsync(string databasePath)
    {
        await using WebApplication server = CreateServer(databasePath);
        await server.StartAsync();
        string[] addresses = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.ToArray();
        using HttpClient client = new HttpClient { BaseAddress = new Uri(addresses.Single()) };
        Guid userId = Guid.NewGuid();
        string path = $"/api/v1/cocktails/ABBAYE/reviews?userId={userId:D}";
        using (HttpResponseMessage compatibility = await SendAsync(client,
            () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/compatibility")))
        {
            Check((await ReadAsync<AppCompatibility>(compatibility)).MinimumVersion == "1.0.0",
                "The compatibility endpoint exposes the configured minimum version.");
        }
        using (HttpResponseMessage emptyResponse = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, path)))
        {
            ReviewPage empty = await ReadAsync<ReviewPage>(emptyResponse);
            Check(emptyResponse.StatusCode == HttpStatusCode.OK && empty.TotalCount == 0,
                "An HTTP client can read an empty cocktail review page.");
            Check(emptyResponse.Headers.CacheControl?.NoStore == true, "Review responses cannot be cached as stale community data.");
        }

        using (HttpResponseMessage response = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = JsonContent.Create(new SubmitReviewRequest("  Visitor  ", 4, "  Très bon 🍹  ", 2), options: JsonOptions)
        }))
        {
            ReviewResponse saved = await ReadAsync<ReviewResponse>(response);
            Check(response.StatusCode == HttpStatusCode.OK && saved.UserName == "Visitor" && saved.Comment == "Très bon 🍹",
                "HTTPS submissions persist trimmed Unicode content.");
        }

        using (HttpResponseMessage ratingOnly = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = JsonContent.Create(new SubmitReviewRequest("Visitor", 4, ""), options: JsonOptions)
        }))
        {
            Check(ratingOnly.StatusCode == HttpStatusCode.OK && (await ReadAsync<ReviewResponse>(ratingOnly)).Comment == "",
                "The API accepts a rating without a comment.");
        }

        using (HttpResponseMessage alcohol = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/cocktails/alcohol-summaries?userId={userId:D}")))
        {
            Check((await ReadAsync<AlcoholSummary[]>(alcohol)) is [{ CocktailId: "ABBAYE", Level: 2 }],
                "The alcohol endpoint returns cached votes, including votes preserved during edits.");
        }

        string otherPath = $"/api/v1/cocktails/ABBAYE/reviews?userId={Guid.NewGuid():D}";
        using (HttpResponseMessage response = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, otherPath)))
        {
            string json = await response.Content.ReadAsStringAsync();
            ReviewPage page = JsonSerializer.Deserialize<ReviewPage>(json, JsonOptions)!;
            Check(page.TotalCount == 1 && page.AverageRating == 4 && !page.Items[0].IsOwnReview,
                "Other installations immediately see the stored review.");
            Check(!json.Contains(userId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                && !json.Contains(userId.ToString("N"), StringComparison.OrdinalIgnoreCase),
                "Public responses do not disclose installation UUIDs.");
        }

        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Get, "/api/v1/cocktails/ABBAYE/reviews");
        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Get,
            $"/api/v1/cocktails/ABBAYE/reviews?userId={Guid.Empty:D}");
        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Get, path + "&limit=101");
        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Get, path + "&before=-1");
        await ExpectAsync(client, HttpStatusCode.NotFound, HttpMethod.Get,
            $"/api/v1/cocktails/UNKNOWN/reviews?userId={userId:D}");
        foreach (SubmitReviewRequest invalid in new SubmitReviewRequest[]
        {
            new SubmitReviewRequest(" ", 3, "Comment"),
            new SubmitReviewRequest(new string('x', 41), 3, "Comment"),
            new SubmitReviewRequest("Visitor", 0, "Comment"),
            new SubmitReviewRequest("Visitor", 6, "Comment"),
            new SubmitReviewRequest("Visitor", 3, "Comment", 3),
            new SubmitReviewRequest("Visitor", 3, new string('x', 2001)),
            new SubmitReviewRequest("Bad\0Name", 3, "Comment"),
            new SubmitReviewRequest(null!, 3, null!)
        })
        {
            using HttpResponseMessage response = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Put, path)
            {
                Content = JsonContent.Create(invalid, options: JsonOptions)
            });
            Check(response.StatusCode == HttpStatusCode.BadRequest, "Invalid review input is rejected without a server error.");
        }

        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Put, path, "{not-json}");
        await ExpectAsync(client, HttpStatusCode.RequestEntityTooLarge, HttpMethod.Put, path,
            "{\"comment\":\"" + new string('x', 20000) + "\"}");
        using (HttpResponseMessage summariesResponse = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/cocktails/review-summaries?userId={userId:D}")))
        {
            ReviewSummary[] summaries = await ReadAsync<ReviewSummary[]>(summariesResponse);
            Check(summaries is [{ CocktailId: "ABBAYE", TotalCount: 1, AverageRating: 4 }], "The summary endpoint matches SQL state.");
        }

        using (HttpResponseMessage plaintext = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get,
            addresses.Single(url => url.StartsWith("http:")) + "/health")))
        {
            Check(plaintext.StatusCode == HttpStatusCode.OK, "The backend accepts HTTP from the TLS-terminating proxy.");
        }

        await Task.Delay(1100);
        Task<HttpResponseMessage>[] burst = Enumerable.Range(0, 6).Select(index =>
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "/health");
            request.Headers.Add("X-Forwarded-For", $"203.0.113.{index + 1}");
            return SendOnceAsync(client, request);
        }).ToArray();
        HttpResponseMessage[] responses = await Task.WhenAll(burst);
        Check(responses.Count(response => response.StatusCode == HttpStatusCode.OK) == 5
            && responses.Count(response => response.StatusCode == HttpStatusCode.TooManyRequests) == 1,
            "The real server limits an IP to five requests, ignoring spoofed forwarding headers.");
        Check(responses.Single(response => response.StatusCode == HttpStatusCode.TooManyRequests).Headers.RetryAfter is not null,
            "Rate-limited clients receive Retry-After.");
        foreach (HttpResponseMessage response in responses)
        {
            response.Dispose();
        }

        await server.StopAsync();
        await using WebApplication restarted = CreateServer(databasePath);
        await restarted.StartAsync();
        string newAddress = restarted.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        using HttpResponseMessage afterRestart = await client.GetAsync(newAddress + path);
        Check((await ReadAsync<ReviewPage>(afterRestart)).TotalCount == 1, "Reviews survive a full HTTP server restart.");
        await restarted.StopAsync();
    }

    private static async Task VerifyPhotosAsync(string directory)
    {
        string idPath = Path.Combine(directory, "Data", "cocktail-ids.json");
        Directory.CreateDirectory(Path.GetDirectoryName(idPath)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Data", "cocktail-ids.json"), idPath);
        string assets = Path.Combine(directory, "Assets");
        string photos = Path.Combine(assets, "Images", "Cocktails");
        Directory.CreateDirectory(photos);
        string manifest = Path.Combine(assets, "assets.json");
        await File.WriteAllTextAsync(manifest, """{"ABBAYE":"../private.jpg"}""");
        bool rejected = false;
        try
        {
            _ = new CocktailPhotoCatalog(assets, new CocktailCatalog(idPath));
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }

        Check(rejected, "Only filenames inside the cocktail photo directory are allowed.");
        await File.WriteAllTextAsync(manifest, """{"ABBAYE":"future.jpg","P'TITE_SIRENE":"sample.jpg"}""");
        byte[] jpeg = [255, 216, 255, 217];
        byte[] jpegXl = [255, 10, 0, 1, 2];
        await File.WriteAllBytesAsync(Path.Combine(photos, "sample.jpeg"), jpeg);
        await File.WriteAllBytesAsync(Path.Combine(photos, "Sample.JXL"), jpegXl);
        await File.WriteAllBytesAsync(Path.Combine(photos, "acapulco.jpg"), jpeg);

        await using WebApplication server = CreateServer(Path.Combine(directory, "photos.db"), directory);
        await server.StartAsync();
        string address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using HttpClient client = new HttpClient { BaseAddress = new Uri(address) };
        string user = $"userId={Guid.NewGuid():D}";
        string path = $"/api/v1/cocktails/P%27TITE_SIRENE/photo?{user}";
        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Get, "/api/v1/cocktails/ABBAYE/photo");
        await ExpectAsync(client, HttpStatusCode.BadRequest, HttpMethod.Get, "/api/v1/cocktails/ABBAYE/photo?userId=invalid");
        await ExpectAsync(client, HttpStatusCode.NotFound, HttpMethod.Get, $"/api/v1/cocktails/UNKNOWN/photo?{user}");
        using (HttpResponseMessage missing = await SendAsync(client,
            () => new HttpRequestMessage(HttpMethod.Get, $"/api/v1/cocktails/ABBAYE/photo?{user}")))
        {
            Check(missing.StatusCode == HttpStatusCode.NoContent && missing.Headers.CacheControl?.NoStore == true,
                "Missing photos are not cached so that new uploads appear immediately.");
        }
        await ExpectAsync(client, HttpStatusCode.NoContent, HttpMethod.Get, $"/api/v1/cocktails/ACAPULCO/photo?{user}");
        using (HttpResponseMessage response = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, path)))
        {
            Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "image/jxl"
                && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(jpegXl),
                "The photo route prefers JPEG XL and preserves its bytes for IDs with apostrophes.");
            Check(response.Headers.CacheControl is { Private: true, MustRevalidate: true, NoStore: false } policy
                && policy.MaxAge == TimeSpan.FromDays(7), "Only private caches may retain a photo for one week.");
        }

        using (HttpResponseMessage original = await SendAsync(client,
            () => new HttpRequestMessage(HttpMethod.Get, path + "&jpegOnly=true")))
        {
            Check(original.Content.Headers.ContentType?.MediaType == "image/jpeg"
                && (await original.Content.ReadAsByteArrayAsync()).SequenceEqual(jpeg), "JPEG fallback streams the original.");
            Check(original.Headers.CacheControl?.MaxAge == TimeSpan.FromDays(7), "The JPEG fallback uses the same cache lifetime.");
        }

        await File.WriteAllBytesAsync(Path.Combine(photos, "future.jpg"), jpeg);
        await ExpectAsync(client, HttpStatusCode.OK, HttpMethod.Get, $"/api/v1/cocktails/ABBAYE/photo?{user}");
        await server.StopAsync();
    }

    private static WebApplication CreateServer(string databasePath, string? contentRoot = null)
    {
        return ServerApplication.Build(["--contentRoot", contentRoot ?? AppContext.BaseDirectory], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = databasePath,
                ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                ["Logging:LogLevel:Default"] = "Error",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Error"
            });
        });
    }

    private static async Task ExpectAsync(HttpClient client, HttpStatusCode status, HttpMethod method, string path, string? json = null)
    {
        using HttpResponseMessage response = await SendAsync(client, () => new HttpRequestMessage(method, path)
        {
            Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json")
        });
        Check(response.StatusCode == status, $"{method} {path.Split('?')[0]} returns {(int)status}.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> createRequest)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            HttpResponseMessage response = await SendOnceAsync(client, createRequest());
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(1050);
        }

        throw new InvalidOperationException("The test client could not obtain a rate-limit permit.");
    }

    private static async Task<HttpResponseMessage> SendOnceAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        {
            return await client.SendAsync(request);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }

        assertions++;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => timestamp;

        public void Advance(TimeSpan duration) => timestamp += duration.Ticks;
    }
}
