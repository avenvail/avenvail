using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Abstractions;

namespace Avenvail.Ocr.Worker.Tests;

/// <summary>Reads each fixture with each preset and reports how many of its expected words were found.</summary>
[Collection("worker")]
public sealed class PresetBenchmark(WorkerFactory factory, ITestOutputHelper output)
{
    public static readonly Dictionary<string, string[]> Fixtures = new()
    {
        ["light.png"] = ["Invoice", "reminder", "order", "48213", "Friday.", "129.50", "dollars."],
        ["dark.png"] = ["Invoice", "reminder", "order", "48213", "Friday.", "129.50", "dollars."],
        ["receipt.png"] = ["CORNER", "MARKET", "2026-11-14", "Coffee", "14.99", "3.49", "5.25", "TOTAL", "23.73"],
        ["receipt-photo.jpg"] = ["CORNER", "MARKET", "2026-11-14", "Coffee", "14.99", "3.49", "5.25", "TOTAL", "23.73"],
    };

    public static async Task<(double Recall, string[] Missing)> RecallAsync(HttpClient client, string fixture, string preset)
    {
        var content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture)));
        content.Headers.ContentType = new MediaTypeHeaderValue(fixture.EndsWith(".jpg", StringComparison.Ordinal) ? "image/jpeg" : "image/png");
        var response = await client.PostAsync(new Uri($"/v1/ocr?preset={preset}", UriKind.Relative), content);
        var result = (await response.Content.ReadFromJsonAsync<OcrResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        var found = result.Words.Select(w => w.Text).ToHashSet();
        var missing = Fixtures[fixture].Where(w => !found.Contains(w)).ToArray();
        return (1 - (double)missing.Length / Fixtures[fixture].Length, missing);
    }

    [TesseractFact]
    public async Task Presets_read_screenshots_and_receipts()
    {
        var client = factory.Authorized();
        var presets = new[] { "auto", "screenshot", "document", "sparse" };
        var results = new Dictionary<(string, string), double>();
        var missed = new List<string>();
        output.WriteLine($"| Fixture | {string.Join(" | ", presets)} |");
        foreach (var fixture in Fixtures.Keys)
        {
            foreach (var preset in presets)
            {
                var (recall, missing) = await RecallAsync(client, fixture, preset);
                results[(fixture, preset)] = recall;
                if (missing.Length > 0)
                {
                    missed.Add($"{fixture} with {preset} missed {string.Join(", ", missing)}");
                }
            }
            output.WriteLine($"| {fixture} | {string.Join(" | ", presets.Select(p => $"{results[(fixture, p)]:P0}"))} |");
        }
        missed.ForEach(output.WriteLine);
        Assert.Equal(1, results[("light.png", "screenshot")]);
        Assert.Equal(1, results[("dark.png", "screenshot")]);
        Assert.Equal(1, results[("light.png", "auto")]);
        Assert.True(results[("receipt.png", "document")] >= 0.85);
        Assert.True(results[("receipt-photo.jpg", "document")] >= 0.8);
        Assert.Equal(1, results[("receipt.png", "sparse")]);
    }
}
