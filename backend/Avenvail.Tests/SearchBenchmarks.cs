using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Storage;
using Xunit.Abstractions;

namespace Avenvail.Tests;

/// <summary>
/// Measures the search migration, index maintenance and queries on a seeded library with plenty of metadata and OCR
/// text. Skipped unless AVENVAIL_SEARCH_BENCH is set to a file count, for example
/// <c>AVENVAIL_SEARCH_BENCH=100000 dotnet test --filter SearchBenchmarks</c>. AVENVAIL_SEARCH_BENCH_LARGE gives that
/// many of the files about 1 MB of extracted text each. AVENVAIL_SEARCH_BENCH_OUT appends a Markdown report to that file.
/// </summary>
public sealed class SearchBenchmarks(ITestOutputHelper output)
{
    private const string PreviousMigration = "20261202070000_AddOpenRouterImages";
    private const string EntriesMigration = "20261202233230_AddSearchEntries";
    private const int Tags = 200;
    private const int TagsPerFile = 3;
    private const double OcrShare = 0.5;
    private const int OcrWords = 320;
    private const int LargeChars = 1_000_000;
    private const int ParagraphWords = 300;
    private const string LargeMarker = "largemarker";

    private readonly StringBuilder _report = new();
    private readonly string[] _vocab = Vocabulary(20_000);
    private string[] _paragraphs = [];

    [BenchFact]
    public async Task Search_at_scale()
    {
        var count = int.Parse(Environment.GetEnvironmentVariable("AVENVAIL_SEARCH_BENCH")!, CultureInfo.InvariantCulture);
        var large = int.Parse(Environment.GetEnvironmentVariable("AVENVAIL_SEARCH_BENCH_LARGE") ?? "0", CultureInfo.InvariantCulture);
        var dir = Directory.CreateTempSubdirectory("avenvail-bench-");
        var path = Path.Combine(dir.FullName, "avenvail.db");
        try
        {
            var options = new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using var db = new AvenvailDbContext(options);
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);

            var sw = Stopwatch.StartNew();
            var seed = Seed(path, count, large);
            Line(large > 0 ? $"## {count:N0} files, {large:N0} with large text" : $"## {count:N0} files");
            Line();
            Line($"Seeded in {sw.Elapsed.TotalSeconds:N1} s: {count * TagsPerFile:N0} tag links, {count * 4:N0} field values, {seed.Attachments:N0} text attachments ({seed.OcrBytes / 1024 / 1024:N0} MB of text). Database {Size(path)} before the migration.");
            Line();
            Line("| Operation | Time |");
            Line("| --- | --- |");

            sw.Restart();
            await db.GetService<IMigrator>().MigrateAsync(EntriesMigration);
            Row("Migration: search entries (copy attachment entries, index names, tags and fields)", sw.Elapsed);
            sw.Restart();
            await db.GetService<IMigrator>().MigrateAsync();
            Row("Migration: passages (index every entry again, with prefixes)", sw.Elapsed);
            var entries = await db.Database.SqlQuery<int>($"""SELECT count(*) AS "Value" FROM "SearchEntries" """).SingleAsync();

            var owner = seed.OwnerId;
            var storage = new GeneratedStorage(this);
            var migrated = Size(path);
            sw.Restart();
            var split = await db.Search.ReconcileAsync(db, storage, NullLogger.Instance, CancellationToken.None);
            Row($"Reconcile after the migration: split {split.AttachmentsSplit:N0} long texts into passages", sw.Elapsed);
            var passages = await db.Database.SqlQuery<int>($"""SELECT count(*) AS "Value" FROM "SearchPassages" """).SingleAsync();
            var q = new[]
            {
                ("Common word", _vocab[1]),
                ("Mid-frequency word", _vocab[400]),
                ("Rare word", _vocab[15_000]),
                ("Two-letter prefix", _vocab[7][..2]),
                ("Three words across sources", $"{seed.TagName} {seed.AltWord} {seed.OcrWord}"),
                ("Phrase", $"\"{seed.Phrase}\""),
                ("Word minus a common word", $"{_vocab[400]} -{_vocab[1]}"),
                ("File name substring", "le-1234"),
                ("No match", "zzzzqqq"),
            };
            foreach (var (label, text) in q)
            {
                var (time, total) = await QueryAsync(db, owner, text);
                Row($"Search: {label} (`{text}`, {total:N0} matches; count, first page and reasons)", time);
            }

            var syntax = new[]
            {
                ("Best match: common word", _vocab[1]),
                ("Best match: mid-frequency word", _vocab[400]),
                ("Best match: three words across sources", $"{seed.TagName} {seed.AltWord} {seed.OcrWord}"),
                ("Filter: word in one field", $"alt-text:{seed.AltWord}"),
                ("Filter: list item", $"labels:{_vocab[1]}"),
                ("Filter: number comparison", "amount>500"),
                ("Filter: word and number comparison", $"{_vocab[400]} amount<100"),
                ("Filter: field has no value", "-note:"),
            };
            foreach (var (label, text) in syntax)
            {
                var (time, total) = await QueryAsync(db, owner, text, label.StartsWith("Best", StringComparison.Ordinal));
                Row($"Search: {label} (`{text}`, {total:N0} matches; count, first page and reasons)", time);
            }

            var palette = new[]
            {
                ("Common word", _vocab[1]),
                ("Mid-frequency word", _vocab[400]),
                ("Three words across sources", $"{seed.TagName} {seed.AltWord} {seed.OcrWord}"),
                ("Word only in attachment text", seed.OcrWord),
            };
            foreach (var (label, text) in palette)
            {
                var (other, otherTotal) = await QueryAsync(db, owner, text, best: true, only: "other");
                var (contents, contentsTotal) = await QueryAsync(db, owner, text, only: "contents");
                Row($"Ctrl K: {label} (`{text}`, only=other Best match, {otherTotal:N0} matches)", other);
                Row($"Ctrl K: {label} (`{text}`, only=contents newest first, {contentsTotal:N0} matches)", contents);
            }

            if (seed.LargeWord is not null)
            {
                var largeText = new[]
                {
                    ("Large text: word, newest first", seed.LargeWord, false),
                    ("Large text: a page of large documents, newest first", LargeMarker, false),
                    ("Large text: Best match, word", seed.LargeWord, true),
                    ("Large text: Best match, a page of large documents", LargeMarker, true),
                    ("Large text: Best match, two words", $"{seed.LargeWord} {LargeMarker}", true),
                    ("Large text: phrase", $"\"{seed.LargePhrase}\"", true),
                };
                foreach (var (label, text, best) in largeText)
                {
                    var (time, total) = await QueryAsync(db, owner, text, best);
                    Row($"Search: {label} (`{text}`, {total:N0} matches; count, first page and reasons)", time);
                }
            }

            var someFiles = await db.Files.OrderBy(f => f.Id).Take(6).Select(f => f.Id).ToListAsync();
            Row("Save: add a tag to one file (median of 5)", await MedianAsync(someFiles, async file =>
            {
                db.FileTags.Add(new FileTag { FileId = file, TagId = seed.SpareTagId });
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }));
            Row("Save: rename one file (median of 5)", await MedianAsync(someFiles, async file =>
            {
                var f = await db.Files.SingleAsync(x => x.Id == file);
                f.DisplayName = $"renamed-{file}.png";
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }));
            var tagFiles = await db.FileTags.CountAsync(ft => ft.TagId == seed.BusyTagId);
            Row($"Save: rename a tag used on {tagFiles:N0} files", await TimeAsync(async () =>
            {
                var tag = await db.Tags.SingleAsync(t => t.Id == seed.BusyTagId);
                tag.Name = "renamed tag";
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }));
            Row($"Save: turn off Include in search for a field on {count:N0} files", await TimeAsync(() => ToggleAsync(db, seed.AltFieldId, false)));
            Row($"Save: turn it back on", await TimeAsync(() => ToggleAsync(db, seed.AltFieldId, true)));
            Row("Reconcile with nothing to fix", await TimeAsync(() => db.Search.ReconcileAsync(db, storage, NullLogger.Instance, CancellationToken.None)));
            Row("Rebuild from scratch (attachments read back from storage)", await TimeAsync(() => db.Search.RebuildAsync(db, storage, NullLogger.Instance, CancellationToken.None)));
            Line();
            var free = await db.Database.SqlQuery<long>($"""SELECT "freelist_count" * (SELECT "page_size" FROM pragma_page_size) AS "Value" FROM pragma_freelist_count""").SingleAsync();
            Line($"{entries:N0} index entries in {passages:N0} passages. Database {migrated} after the migrations and {Size(path)} at the end, {free / 1024 / 1024:N0} MB of it free pages.");
            Line();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            output.WriteLine(_report.ToString());
            if (Environment.GetEnvironmentVariable("AVENVAIL_SEARCH_BENCH_OUT") is { } file)
            {
                await File.AppendAllTextAsync(file, _report.ToString());
            }
            if (Environment.GetEnvironmentVariable("AVENVAIL_SEARCH_BENCH_KEEP") is null)
            {
                dir.Delete(true);
            }
            else
            {
                await File.AppendAllTextAsync("/tmp/bench-path.txt", path);
            }
        }
    }

    private static async Task ToggleAsync(AvenvailDbContext db, Guid fieldId, bool on)
    {
        var field = await db.Set<FieldDefinition>().SingleAsync(f => f.Id == fieldId);
        field.Searchable = on;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<(TimeSpan, int)> QueryAsync(AvenvailDbContext db, Guid owner, string text, bool best = false, string? only = null)
    {
        var times = new List<TimeSpan>();
        var total = 0;
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            var search = await SearchFilters.ParseAsync(db, text, owner, CancellationToken.None);
            Assert.True(search.IsValid, text);
            var query = SearchFilters.Apply(db, db.Files.Where(f => f.OwnerId == owner && f.State == FileState.Active), search, owner);
            if (!search.Text.IsEmpty)
            {
                query = db.Search.Filter(db, query, search.Text, owner);
            }
            if (only is not null)
            {
                query = db.Search.SplitByContents(db, query, search.Text, owner, contents: only == "contents");
            }
            total = await query.CountAsync();
            var page = best
                ? await query.Join(db.Search.Scores(db, search.Text, owner), f => f.Id, s => s.FileId, (f, s) => new { f.Id, s.Score })
                    .OrderByDescending(x => x.Score).ThenByDescending(x => x.Id).Take(61).Select(x => x.Id).ToListAsync()
                : await query.OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).Take(61).Select(f => f.Id).ToListAsync();
            await db.Search.MatchesAsync(db, only == "contents" ? search.Text : search.Highlight, search.Text, owner, page, 3, CancellationToken.None);
            times.Add(sw.Elapsed);
        }
        return (times.Order().ElementAt(times.Count / 2), total);
    }

    private static async Task<TimeSpan> MedianAsync(List<Guid> files, Func<Guid, Task> action)
    {
        await action(files[0]);
        var times = new List<TimeSpan>();
        foreach (var file in files.Skip(1))
        {
            times.Add(await TimeAsync(() => action(file)));
        }
        return times.Order().ElementAt(times.Count / 2);
    }

    private static async Task<TimeSpan> TimeAsync(Func<Task> action)
    {
        var sw = Stopwatch.StartNew();
        await action();
        return sw.Elapsed;
    }

    private void Line(string text = "") => _report.AppendLine(text);

    private void Row(string label, TimeSpan time) =>
        Line($"| {label} | {(time.TotalSeconds >= 1 ? $"{time.TotalSeconds:N1} s" : $"{time.TotalMilliseconds:N0} ms")} |");

    private static string Size(string path) => $"{new FileInfo(path).Length / 1024.0 / 1024.0:N0} MB";

    private sealed record Seeded(Guid OwnerId, Guid BusyTagId, Guid SpareTagId, Guid AltFieldId, string TagName, string AltWord, string OcrWord, string Phrase, int Attachments, long OcrBytes)
    {
        public string? LargeWord { get; init; }

        public string? LargePhrase { get; init; }
    }

    private static string Key(Guid id) => id.ToString().ToUpperInvariant();

    private static string Date(DateTime d) => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    /// <summary>Fills the database at the previous migration with raw SQL, so seeding doesn't depend on the current model.</summary>
    private Seeded Seed(string path, int count, int large)
    {
        if (large > 0)
        {
            var pool = new Random(11);
            _paragraphs = [.. Enumerable.Range(0, 10_000).Select(_ => Words(pool, ParagraphWords))];
        }
        var largeEvery = large > 0 ? Math.Max(count / large, 1) : 0;
        string? largeWord = null, largePhrase = null;
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var tx = connection.BeginTransaction();
        var random = new Random(42);
        var now = DateTime.UtcNow;
        var owner = Guid.CreateVersion7();
        Insert(connection, tx, "Users")(new() { ["Id"] = Key(owner), ["UserName"] = "bench", ["NormalizedUserName"] = "BENCH", ["Role"] = "Admin", ["CreatedAt"] = Date(now) });

        var tagIds = Enumerable.Range(0, Tags + 1).Select(_ => Guid.CreateVersion7()).ToArray();
        var tags = Insert(connection, tx, "Tags");
        for (var i = 0; i < tagIds.Length; i++)
        {
            var name = $"{_vocab[i * 37 % 2000]} {i}";
            tags(new() { ["Id"] = Key(tagIds[i]), ["OwnerId"] = Key(owner), ["Name"] = name, ["NormalizedName"] = name.ToUpperInvariant(), ["CreatedAt"] = Date(now) });
        }

        var alt = Guid.CreateVersion7();
        var labels = Guid.CreateVersion7();
        var note = Guid.CreateVersion7();
        var amount = Guid.CreateVersion7();
        var fields = Insert(connection, tx, "FieldDefinitions");
        foreach (var (id, key, type) in new[] { (alt, "alt-text", "long-text"), (labels, "labels", "list"), (note, "note", "text"), (amount, "amount", "number") })
        {
            fields(new() { ["Id"] = Key(id), ["OwnerId"] = Key(owner), ["Key"] = key, ["Label"] = key, ["Type"] = type, ["ShowOnShares"] = 0, ["CreatedAt"] = Date(now), ["UpdatedAt"] = Date(now) });
        }

        var files = Insert(connection, tx, "Files");
        var links = Insert(connection, tx, "FileTags");
        var values = Insert(connection, tx, "FileFields");
        var blobs = Insert(connection, tx, "Blobs");
        var attachments = Insert(connection, tx, "Attachments");
        var index = Insert(connection, tx, "AttachmentSearch");
        string? phrase = null, altWord = null, ocrWord = null, tagName = null;
        var attachmentCount = 0;
        long ocrBytes = 0;
        for (var i = 0; i < count; i++)
        {
            var fileId = Guid.CreateVersion7();
            var name = $"file-{i}.png";
            files(new()
            {
                ["Id"] = Key(fileId),
                ["OwnerId"] = Key(owner),
                ["DisplayName"] = name,
                ["OriginalName"] = name,
                ["MimeType"] = "image/png",
                ["Size"] = 1000,
                ["State"] = "Active",
                ["CreatedAt"] = Date(now.AddSeconds(-i)),
                ["Revision"] = 1,
            });
            var fileTags = Enumerable.Range(0, TagsPerFile).Select(_ => random.Next(1, Tags + 1)).Distinct().ToList();
            foreach (var t in fileTags)
            {
                links(new() { ["FileId"] = Key(fileId), ["TagId"] = Key(tagIds[t]), ["CreatedAt"] = Date(now) });
            }
            var altText = Words(random, 25);
            var labelItems = Enumerable.Range(0, 5).Select(_ => Pick(random)).ToList();
            var noteText = Words(random, 8);
            void Value(Guid field, object value, string? filter, double? number = null) => values(new()
            {
                ["FileId"] = Key(fileId),
                ["FieldId"] = Key(field),
                ["Value"] = JsonSerializer.Serialize(value),
                ["FilterText"] = filter,
                ["NumberValue"] = number,
                ["Source"] = "workflow",
                ["UpdatedAt"] = Date(now),
            });
            Value(alt, altText, altText.ToLowerInvariant());
            Value(labels, labelItems, "\n" + string.Join('\n', labelItems).ToLowerInvariant() + "\n");
            Value(note, noteText, noteText.ToLowerInvariant());
            Value(amount, i % 1000, null, i % 1000);
            var isLarge = largeEvery > 0 && i % largeEvery == 0 && i / largeEvery < large;
            if (isLarge || random.NextDouble() < OcrShare)
            {
                var text = isLarge ? Large(i) : Ocr(i);
                var blobId = Guid.CreateVersion7();
                var attachmentId = Guid.CreateVersion7();
                blobs(new() { ["Id"] = Key(blobId), ["ProviderId"] = "bench", ["ObjectKey"] = $"{(isLarge ? "big" : "ocr")}/{i}", ["Size"] = text.Length, ["State"] = "Active", ["CreatedAt"] = Date(now) });
                attachments(new()
                {
                    ["Id"] = Key(attachmentId),
                    ["FileId"] = Key(fileId),
                    ["OwnerId"] = Key(owner),
                    ["Name"] = "OCR text",
                    ["NormalizedName"] = "ocr text",
                    ["Kind"] = "text",
                    ["BlobId"] = Key(blobId),
                    ["Size"] = text.Length,
                    ["Source"] = "workflow",
                    ["CreatedAt"] = Date(now),
                });
                index(new() { ["AttachmentId"] = Key(attachmentId), ["FileId"] = Key(fileId), ["Body"] = text });
                attachmentCount++;
                ocrBytes += text.Length;
                if (phrase is null)
                {
                    var words = text.Split(' ');
                    phrase = $"{words[10]} {words[11]}";
                    ocrWord = words[20];
                    altWord = altText.Split(' ')[3];
                    tagName = _vocab[fileTags[0] * 37 % 2000];
                }
                if (isLarge && largeWord is null)
                {
                    var words = text.Split(' ');
                    largeWord = words[50];
                    largePhrase = $"{words[100]} {words[101]}";
                }
            }
        }
        tx.Commit();
        return new Seeded(owner, tagIds[1], tagIds[0], alt, tagName!, altWord!, ocrWord!, phrase!, attachmentCount, ocrBytes)
        {
            LargeWord = largeWord,
            LargePhrase = largePhrase,
        };
    }

    private static Action<Dictionary<string, object?>> Insert(SqliteConnection connection, SqliteTransaction tx, string table)
    {
        var columns = new List<(string Name, string Type, bool Required)>();
        using (var info = connection.CreateCommand())
        {
            info.Transaction = tx;
            info.CommandText = $"""SELECT "name", "type", "notnull", "dflt_value", "pk" FROM pragma_table_xinfo('{table}') WHERE "hidden" = 0""";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1));
            }
        }
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""INSERT INTO "{table}" ({string.Join(", ", columns.Select(c => $"\"{c.Name}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"@p{i}"))})""";
        var parameters = columns.Select((_, i) => command.Parameters.Add(new SqliteParameter($"@p{i}", null))).ToArray();
        command.Prepare();
        return row =>
        {
            for (var i = 0; i < columns.Count; i++)
            {
                var (name, type, required) = columns[i];
                parameters[i].Value = row.TryGetValue(name, out var v) && v is not null ? v
                    : !required ? DBNull.Value
                    : type.StartsWith("INTEGER", StringComparison.OrdinalIgnoreCase) || type.StartsWith("REAL", StringComparison.OrdinalIgnoreCase) ? 0
                    : type.StartsWith("BLOB", StringComparison.OrdinalIgnoreCase) ? Array.Empty<byte>()
                    : "";
            }
            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException e)
            {
                throw new InvalidOperationException($"{table}: {string.Join(", ", columns.Select((c, i) => $"{c.Name}:{c.Type}:{c.Required}={parameters[i].Value}"))}", e);
            }
        };
    }

    private string Pick(Random random) => _vocab[(int)(_vocab.Length * Math.Pow(random.NextDouble(), 3))];

    private string Words(Random random, int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => Pick(random)));

    /// <summary>The OCR text of attachment <paramref name="i"/>, generated again on read so storage needs no files.</summary>
    private string Ocr(int i) => Words(new Random(i * 7919 + 1), OcrWords);

    /// <summary>
    /// About 1 MB of text for file <paramref name="i"/>, drawn from a shared pool of paragraphs so documents share phrases.
    /// <see cref="LargeMarker"/> appears only in these documents.
    /// </summary>
    private string Large(int i)
    {
        var random = new Random(i * 104729 + 3);
        var text = new StringBuilder(LargeChars + 4096);
        for (var n = 0; text.Length < LargeChars; n++)
        {
            text.Append(text.Length > 0 ? " " : "").Append(_paragraphs[random.Next(_paragraphs.Length)]);
            if (n % 100 == 50)
            {
                text.Append(' ').Append(LargeMarker);
            }
        }
        return text.ToString(0, LargeChars);
    }

    private static string[] Vocabulary(int size)
    {
        var random = new Random(7);
        string[] syllables = ["ka", "lo", "mi", "ne", "ru", "sa", "to", "vi", "ze", "po", "an", "el", "ir", "on", "ub", "ta", "de", "fo", "gu", "hi"];
        var words = new HashSet<string>();
        while (words.Count < size)
        {
            words.Add(string.Concat(Enumerable.Range(0, random.Next(2, 5)).Select(_ => syllables[random.Next(syllables.Length)])));
        }
        return [.. words];
    }

    private sealed class GeneratedStorage(SearchBenchmarks bench) : IStorageProvider
    {
        public string Id => "bench";

        public Task<Stream> OpenReadAsync(string key, ReadRange? range, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(key.StartsWith("big/", StringComparison.Ordinal)
                ? bench.Large(int.Parse(key["big/".Length..], CultureInfo.InvariantCulture))
                : bench.Ocr(int.Parse(key["ocr/".Length..], CultureInfo.InvariantCulture)))));

        public Task<StoredObject> PutAsync(string key, Stream content, CancellationToken ct) => throw new NotSupportedException();

        public Task<ObjectMetadata> StatAsync(string key, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteAsync(string key, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class BenchFactAttribute : FactAttribute
    {
        public BenchFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("AVENVAIL_SEARCH_BENCH") is null)
            {
                Skip = "Search benchmarks run only when AVENVAIL_SEARCH_BENCH is set to a file count.";
            }
        }
    }
}
