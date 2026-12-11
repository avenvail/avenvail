using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.Runtime.Internal.Auth;
using Avenvail.Plugins.Ai;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Ocr;
using Avenvail.Plugins.Workflows;
using static Avenvail.Tests.ConnectionFakes;

namespace Avenvail.Tests;

/// <summary>The hosted OCR connection types against their providers' documented request and response shapes.</summary>
public sealed class CloudOcrTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly byte[] Pdf = "%PDF-1.7\n"u8.ToArray();

    private static OcrRequest Image(OcrPreset preset = OcrPreset.Auto, string type = "image/png") =>
        new(new MemoryStream(Png), type, Png.Length, [], preset, "key-1") { Width = 1000, Height = 500, Timeout = TimeSpan.FromSeconds(30) };

    private static OcrRequest Document(string type = OcrMediaTypes.Pdf) =>
        new(new MemoryStream(Pdf), type, Pdf.Length, [], OcrPreset.Auto, "key-1") { Timeout = TimeSpan.FromSeconds(30) };

    private static JsonObject GooglePage(int number, string text) => new()
    {
        ["context"] = new JsonObject { ["pageNumber"] = number },
        ["fullTextAnnotation"] = new JsonObject
        {
            ["text"] = text,
            ["pages"] = new JsonArray(new JsonObject { ["property"] = new JsonObject { ["detectedLanguages"] = new JsonArray(new JsonObject { ["languageCode"] = "en" }) } }),
        },
    };

    [Fact]
    public async Task Google_vision_reads_pdfs_five_pages_per_request_until_the_last()
    {
        var service = new FakeService((_, body) =>
        {
            var pages = JsonNode.Parse(body!)!["requests"]![0]!["pages"] as JsonArray;
            var numbers = pages is null ? [1, 2, 3, 4, 5] : pages.Select(p => (int)p!).ToArray();
            var blank = new JsonObject { ["context"] = new JsonObject { ["pageNumber"] = 3 } };
            return Json(new JsonObject
            {
                ["responses"] = new JsonArray(new JsonObject
                {
                    ["responses"] = new JsonArray([.. numbers.Select(n => n == 3 ? blank.DeepClone() : GooglePage(n, $"Page {n}\n"))]),
                    ["totalPages"] = 7,
                }),
            });
        });
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));

        var result = await client.RecognizeAsync(Document(), CancellationToken.None);

        Assert.Equal(2, service.Requests.Count);
        Assert.All(service.Requests, r => Assert.Equal("https://vision.googleapis.com/v1/files:annotate", r.Request.RequestUri!.ToString()));
        var first = JsonNode.Parse(service.Requests[0].Body!)!["requests"]![0]!;
        Assert.Equal(Convert.ToBase64String(Pdf), (string?)first["inputConfig"]!["content"]);
        Assert.Equal("application/pdf", (string?)first["inputConfig"]!["mimeType"]);
        Assert.Null(first["pages"]);
        Assert.Equal([6, 7], JsonNode.Parse(service.Requests[1].Body!)!["requests"]![0]!["pages"]!.AsArray().Select(p => (int)p!));
        Assert.Equal(string.Join("\n\n", Enumerable.Range(1, 7).Where(n => n != 3).Select(n => $"Page {n}")), result.Text);
        Assert.Equal((7, 7), (result.Pages, result.PageCount));
        Assert.Equal(["en"], result.Languages);
        Assert.Empty(result.Words);
        Assert.Contains(OcrMediaTypes.Pdf, client.MediaTypes!);
    }

    private static HttpResponseMessage GoogleBatch(string? body, int total, Func<int, bool>? returned = null)
    {
        var pages = JsonNode.Parse(body!)!["requests"]![0]!["pages"] as JsonArray;
        var numbers = pages is null ? Enumerable.Range(1, Math.Min(5, total)) : pages.Select(p => (int)p!);
        return Json(new JsonObject
        {
            ["responses"] = new JsonArray(new JsonObject
            {
                ["responses"] = new JsonArray([.. numbers.Where(returned ?? (_ => true)).Select(n => (JsonNode)GooglePage(n, $"Page {n}"))]),
                ["totalPages"] = total,
            }),
        });
    }

    [Fact]
    public async Task Google_vision_stops_long_pdfs_at_its_page_limit_and_says_so()
    {
        var service = new FakeService((_, body) => GoogleBatch(body, 80));
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));

        var result = await client.RecognizeAsync(Document(), CancellationToken.None);

        Assert.Equal(GoogleVisionConnection.MaxPages / GoogleVisionConnection.PagesPerRequest, service.Requests.Count);
        Assert.Equal([46, 47, 48, 49, 50], JsonNode.Parse(service.Requests[^1].Body!)!["requests"]![0]!["pages"]!.AsArray().Select(p => (int)p!));
        Assert.Equal((50, 80), (result.Pages, result.PageCount));
    }

    [Fact]
    public async Task Google_vision_fails_when_a_batch_leaves_out_a_page_it_was_asked_for()
    {
        var service = new FakeService((_, body) => GoogleBatch(body, 7, page => page != 6));
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));

        var e = await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(Document(), CancellationToken.None));

        Assert.Equal("provider_invalid_response", e.Code);
        Assert.Contains("page 6", e.Message);
    }

    [Fact]
    public async Task Google_vision_refuses_files_too_large_for_its_json_request_limit()
    {
        var service = new FakeService((_, _) => throw new InvalidOperationException("Nothing should be sent."));
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));
        var big = new OcrRequest(new MemoryStream(), OcrMediaTypes.Pdf, GoogleVisionConnection.MaxImageBytes + 1, [], OcrPreset.Auto, "key");

        var e = await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(big, CancellationToken.None));

        Assert.Equal("ocr_image_too_large", e.Code);
        Assert.Contains("7 MiB", e.Message);
        Assert.True(Convert.ToBase64String(new byte[GoogleVisionConnection.MaxImageBytes]).Length < GoogleVisionConnection.MaxJsonBytes - 1_000);
    }

    [Fact]
    public async Task Google_vision_sends_base64_unescaped_and_checks_the_encoded_request_size()
    {
        var service = new FakeService((_, body) => GoogleBatch(body, 1));
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));
        var plus = Enumerable.Repeat((byte)0xFB, 3_000).ToArray();
        Assert.Contains('+', Convert.ToBase64String(plus));

        await client.RecognizeAsync(new OcrRequest(new MemoryStream(plus), OcrMediaTypes.Pdf, plus.Length, [], OcrPreset.Auto, "key"), CancellationToken.None);

        var sent = service.Requests[0].Body!;
        Assert.Contains(Convert.ToBase64String(plus), sent);
        Assert.DoesNotContain("\\u002B", sent);

        var oversized = new JsonObject { ["requests"] = new JsonArray(new JsonObject { ["image"] = new JsonObject { ["content"] = new string('+', GoogleVisionConnection.MaxJsonBytes) } }) };
        var e = Assert.Throws<NodeException>(() => client.Annotate(oversized));
        Assert.Equal("ocr_image_too_large", e.Code);
        Assert.Equal(ExternalOutcome.NotSent, e.Outcome);
    }

    [Fact]
    public async Task Azure_reads_every_page_of_a_pdf_and_office_files()
    {
        var service = new FakeService((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.TryAddWithoutValidation("Operation-Location", "https://ocr.cognitiveservices.azure.com/documentintelligence/documentModels/prebuilt-read/analyzeResults/r1");
                accepted.Headers.TryAddWithoutValidation("Retry-After", "0");
                return accepted;
            }
            return Json(JsonNode.Parse("""
                { "status": "succeeded", "analyzeResult": { "content": "Invoice\nPage two", "pages": [
                  { "unit": "inch", "width": 8.5, "height": 11, "words": [ { "content": "Invoice", "polygon": [1, 1, 2, 1, 2, 1.2, 1, 1.2], "confidence": 0.99, "span": { "offset": 0, "length": 7 } } ] },
                  { "unit": "inch", "width": 8.5, "height": 11, "words": [] } ] } }
                """)!);
        });
        var client = new AzureDocumentIntelligenceConnectionType.Client(Context(new AzureDocumentIntelligenceConnection.Settings("https://ocr.cognitiveservices.azure.com", "azure-key"), service));

        var result = await client.RecognizeAsync(Document(), CancellationToken.None);

        Assert.Equal(Convert.ToBase64String(Pdf), (string?)JsonNode.Parse(service.Requests[0].Body!)!["base64Source"]);
        Assert.Equal("Invoice\nPage two", result.Text);
        Assert.Equal(2, result.Pages);
        Assert.Empty(result.Words);
        Assert.Equal((0, 0), (result.Width, result.Height));
        Assert.Contains(OcrMediaTypes.Docx, client.MediaTypes!);
        Assert.Contains(OcrMediaTypes.Xlsx, client.MediaTypes!);
        Assert.Contains(OcrMediaTypes.Pptx, client.MediaTypes!);
    }

    [Fact]
    public void Textract_reads_images_only_because_its_bytes_field_takes_png_and_jpeg()
    {
        var client = new TextractConnectionType.Client(Context(new TextractConnection.Settings("us-east-1", "AKIAIOSFODNN7EXAMPLE", "secret")));
        Assert.Equal(["image/png", "image/jpeg"], client.MediaTypes!);
    }

    [Fact]
    public async Task Mistral_sends_pdfs_as_a_document_url_and_joins_the_pages()
    {
        var service = new FakeService((_, _) => Json(JsonNode.Parse("""
            { "pages": [ { "index": 0, "markdown": "# Page one", "dimensions": { "dpi": 200, "width": 1700, "height": 2200 } }, { "index": 1, "markdown": "Page two" } ] }
            """)!));
        var client = new MistralOcrConnectionType.Client(Context(new MistralOcrConnection.Settings("mistral-key"), service));

        var result = await client.RecognizeAsync(Document(), CancellationToken.None);

        var sent = JsonNode.Parse(service.Requests[0].Body!)!["document"]!;
        Assert.Equal("document_url", (string?)sent["type"]);
        Assert.Equal("data:application/pdf;base64," + Convert.ToBase64String(Pdf), (string?)sent["document_url"]);
        Assert.Equal("# Page one\n\nPage two", result.Text);
        Assert.Equal(2, result.Pages);
        Assert.Equal((0, 0), (result.Width, result.Height));
        Assert.DoesNotContain(OcrMediaTypes.Docx, client.MediaTypes!);
    }

    [Fact]
    public async Task LlamaParse_names_office_files_by_their_extension()
    {
        var service = new FakeService((request, _) => request.Method == HttpMethod.Post
            ? Json(new JsonObject { ["id"] = "job-1" })
            : Json(new JsonObject { ["job"] = new JsonObject { ["id"] = "job-1", ["status"] = "COMPLETED" }, ["text_full"] = "Quarterly plan" }));
        var client = new LlamaParseConnectionType.Client(Context(new LlamaParseConnection.Settings("llx-key"), service));

        var result = await client.RecognizeAsync(Document(OcrMediaTypes.Pptx), CancellationToken.None);

        Assert.Contains("filename=document.pptx", service.Requests[0].Body);
        Assert.Equal("Quarterly plan", result.Text);
        Assert.Contains(OcrMediaTypes.Pdf, client.MediaTypes!);
        Assert.Contains("application/epub+zip", client.MediaTypes!);
    }

    [Fact]
    public void Extract_text_explains_a_file_the_connection_does_not_read()
    {
        var pdf = ExtractTextExecutor.Unsupported("scan.pdf", OcrMediaTypes.Pdf, OcrMediaTypes.Images);
        Assert.StartsWith("“scan.pdf” is PDF, which this OCR connection doesn't read. It reads PNG, JPEG, WebP, GIF and BMP.", pdf);
        Assert.Contains("Read document text", pdf);

        var image = ExtractTextExecutor.Unsupported("photo.avif", "image/avif", ["image/png", OcrMediaTypes.Pdf]);
        Assert.Equal("“photo.avif” is AVIF, which this OCR connection doesn't read. It reads PNG and PDF. Convert the image first.", image);
    }

    [Fact]
    public async Task Google_vision_sends_the_image_inline_with_the_key_header_and_reads_words_by_line()
    {
        var service = new FakeService((_, _) => Json(JsonNode.Parse("""
            { "responses": [ { "fullTextAnnotation": { "text": "Total 12.50\nPaid\n", "pages": [ { "width": 1000, "height": 500,
              "property": { "detectedLanguages": [ { "languageCode": "en" } ] },
              "blocks": [ { "paragraphs": [ { "words": [
                { "confidence": 0.9, "boundingBox": { "vertices": [ { "x": 10, "y": 20 }, { "x": 60, "y": 20 }, { "x": 60, "y": 40 }, { "x": 10, "y": 40 } ] },
                  "symbols": [ { "text": "T" }, { "text": "o" }, { "text": "t" }, { "text": "a" }, { "text": "l", "property": { "detectedBreak": { "type": "SPACE" } } } ] },
                { "confidence": 0.8, "boundingBox": { "vertices": [ { "x": 70, "y": 20 }, { "x": 120, "y": 20 }, { "x": 120, "y": 40 }, { "x": 70, "y": 40 } ] },
                  "symbols": [ { "text": "1" }, { "text": "2" }, { "text": "." }, { "text": "5" }, { "text": "0", "property": { "detectedBreak": { "type": "EOL_SURE_SPACE" } } } ] },
                { "confidence": 1.0, "boundingBox": { "vertices": [ { "y": 50 }, { "x": 40, "y": 50 }, { "x": 40, "y": 70 }, { "y": 70 } ] },
                  "symbols": [ { "text": "P" }, { "text": "a" }, { "text": "i" }, { "text": "d", "property": { "detectedBreak": { "type": "LINE_BREAK" } } } ] }
              ] } ] } ] } ] } } ] }
            """)!));
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));

        var result = await client.RecognizeAsync(Image(), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("https://vision.googleapis.com/v1/images:annotate", request.RequestUri!.ToString());
        Assert.Equal("vision-key", request.Headers.GetValues("x-goog-api-key").Single());
        var sent = JsonNode.Parse(body!)!["requests"]![0]!;
        Assert.Equal(Convert.ToBase64String(Png), (string?)sent["image"]!["content"]);
        Assert.Equal("DOCUMENT_TEXT_DETECTION", (string?)sent["features"]![0]!["type"]);
        Assert.Equal("Total 12.50\nPaid\n", result.Text);
        Assert.Equal(["Total", "12.50", "Paid"], result.Words.Select(w => w.Text));
        Assert.Equal([0, 0, 1], result.Words.Select(w => w.Line));
        Assert.Equal(new OcrWord("Paid", 1.0, 0, 50, 40, 20, 1), result.Words[2]);
        Assert.Equal(0.8929, result.Confidence);
        Assert.Equal(["en"], result.Languages);
        Assert.Equal((1000, 500), (result.Width, result.Height));
    }

    [Fact]
    public async Task Google_vision_uses_scene_text_detection_for_sparse_text_and_reports_image_errors()
    {
        var service = new FakeService((_, _) => Json(JsonNode.Parse("""{ "responses": [ { "error": { "code": 3, "status": "INVALID_ARGUMENT", "message": "Bad image data." } } ] }""")!));
        var client = new GoogleVisionConnectionType.Client(Context(new GoogleVisionConnection.Settings("vision-key"), service));

        var e = await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(Image(OcrPreset.Sparse), CancellationToken.None));

        Assert.Equal("TEXT_DETECTION", (string?)JsonNode.Parse(service.Requests[0].Body!)!["requests"]![0]!["features"]![0]!["type"]);
        Assert.Equal("ocr_invalid_argument", e.Code);
        Assert.Equal("Bad image data.", e.Detail);
    }

    [Fact]
    public async Task Google_vision_test_reports_a_disabled_api()
    {
        var service = new FakeService((_, _) => Json(JsonNode.Parse("""
            { "error": { "code": 403, "status": "PERMISSION_DENIED", "message": "Cloud Vision API has not been used in project 1.", "details": [ { "reason": "SERVICE_DISABLED" } ] } }
            """)!, HttpStatusCode.Forbidden));

        var result = await new GoogleVisionConnectionType().TestAsync(Context(new GoogleVisionConnection.Settings("vision-key"), service), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Failed, result.Status);
        Assert.Contains("isn't turned on", result.Checks.Single(c => c.Id == ConnectionChecks.Auth).Message);
        Assert.Equal("""{"requests":[]}""", service.Requests[0].Body);
    }

    [Fact]
    public async Task Azure_analyzes_then_polls_the_operation_and_numbers_words_by_line()
    {
        var polls = 0;
        var service = new FakeService((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.TryAddWithoutValidation("Operation-Location", "https://ocr.cognitiveservices.azure.com/documentintelligence/documentModels/prebuilt-read/analyzeResults/r1?api-version=2024-11-30");
                accepted.Headers.TryAddWithoutValidation("Retry-After", "0");
                return accepted;
            }
            return polls++ == 0
                ? Json(new JsonObject { ["status"] = "running" })
                : Json(JsonNode.Parse("""
                    { "status": "succeeded", "analyzeResult": { "content": "Hello world\nBye", "languages": [ { "locale": "en" } ], "pages": [ { "width": 1000, "height": 500, "unit": "pixel",
                      "lines": [ { "content": "Hello world", "spans": [ { "offset": 0, "length": 11 } ] }, { "content": "Bye", "spans": [ { "offset": 12, "length": 3 } ] } ],
                      "words": [
                        { "content": "Hello", "polygon": [10, 10, 60, 10, 60, 30, 10, 30], "confidence": 0.99, "span": { "offset": 0, "length": 5 } },
                        { "content": "world", "polygon": [70, 10, 120, 10, 120, 30, 70, 30], "confidence": 0.97, "span": { "offset": 6, "length": 5 } },
                        { "content": "Bye", "polygon": [10, 40, 40, 40, 40, 60, 10, 60], "confidence": 0.5, "span": { "offset": 12, "length": 3 } } ] } ] } }
                    """)!);
        });
        var client = new AzureDocumentIntelligenceConnectionType.Client(Context(new AzureDocumentIntelligenceConnection.Settings("https://ocr.cognitiveservices.azure.com", "azure-key"), service));

        var result = await client.RecognizeAsync(Image(), CancellationToken.None);

        Assert.Equal(3, service.Requests.Count);
        var (analyze, body) = service.Requests[0];
        Assert.Equal("https://ocr.cognitiveservices.azure.com/documentintelligence/documentModels/prebuilt-read:analyze?api-version=2024-11-30", analyze.RequestUri!.ToString());
        Assert.Equal("azure-key", analyze.Headers.GetValues("Ocp-Apim-Subscription-Key").Single());
        Assert.Equal(Convert.ToBase64String(Png), (string?)JsonNode.Parse(body!)!["base64Source"]);
        Assert.All(service.Requests.Skip(1), r => Assert.Equal("azure-key", r.Request.Headers.GetValues("Ocp-Apim-Subscription-Key").Single()));
        Assert.Equal("Hello world\nBye", result.Text);
        Assert.Equal([0, 0, 1], result.Words.Select(w => w.Line));
        Assert.Equal(new OcrWord("world", 0.97, 70, 10, 50, 20, 0), result.Words[1]);
        Assert.Equal(["en"], result.Languages);
        Assert.Contains("image/png", client.MediaTypes!);
        Assert.DoesNotContain("image/webp", client.MediaTypes!);
    }

    [Fact]
    public async Task Azure_reports_a_failed_analysis_with_the_service_message()
    {
        var service = new FakeService((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.TryAddWithoutValidation("Operation-Location", "https://ocr.cognitiveservices.azure.com/documentintelligence/documentModels/prebuilt-read/analyzeResults/r1?api-version=2024-11-30");
                accepted.Headers.TryAddWithoutValidation("Retry-After", "0");
                return accepted;
            }
            return Json(JsonNode.Parse("""{ "status": "failed", "error": { "code": "InvalidRequest", "message": "Invalid request.", "innererror": { "code": "InvalidContent", "message": "The file is corrupted." } } }""")!);
        });
        var client = new AzureDocumentIntelligenceConnectionType.Client(Context(new AzureDocumentIntelligenceConnection.Settings("https://ocr.cognitiveservices.azure.com", "azure-key"), service));

        var e = await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(Image(), CancellationToken.None));

        Assert.Equal("ocr_failed", e.Code);
        Assert.Equal("The file is corrupted.", e.Detail);
        Assert.False(e.Retryable);
    }

    [Fact]
    public async Task Textract_signs_with_signature_version_4_and_reads_lines_and_words_in_pixels()
    {
        var service = new FakeService((_, _) => Json(JsonNode.Parse("""
            { "Blocks": [
              { "BlockType": "PAGE", "Id": "p" },
              { "BlockType": "LINE", "Id": "l1", "Text": "Total 12.50", "Relationships": [ { "Type": "CHILD", "Ids": ["w1", "w2"] } ] },
              { "BlockType": "LINE", "Id": "l2", "Text": "Paid", "Relationships": [ { "Type": "CHILD", "Ids": ["w3"] } ] },
              { "BlockType": "WORD", "Id": "w1", "Text": "Total", "Confidence": 99.5, "Geometry": { "BoundingBox": { "Left": 0.01, "Top": 0.04, "Width": 0.05, "Height": 0.04 } } },
              { "BlockType": "WORD", "Id": "w2", "Text": "12.50", "Confidence": 90, "Geometry": { "BoundingBox": { "Left": 0.07, "Top": 0.04, "Width": 0.05, "Height": 0.04 } } },
              { "BlockType": "WORD", "Id": "w3", "Text": "Paid", "Confidence": 80, "Geometry": { "BoundingBox": { "Left": 0.01, "Top": 0.1, "Width": 0.04, "Height": 0.04 } } } ] }
            """)!));
        var settings = new TextractConnection.Settings("eu-west-1", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");
        var client = new TextractConnectionType.Client(Context(settings, service));

        var result = await client.RecognizeAsync(Image(), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("https://textract.eu-west-1.amazonaws.com/", request.RequestUri!.ToString());
        Assert.Equal("Textract.DetectDocumentText", request.Headers.GetValues("X-Amz-Target").Single());
        Assert.Equal("application/x-amz-json-1.1", request.Content!.Headers.ContentType!.ToString());
        Assert.Equal(Convert.ToBase64String(Png), (string?)JsonNode.Parse(body!)!["Document"]!["Bytes"]);
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/", request.Headers.GetValues("Authorization").Single());
        Assert.Equal("Total 12.50\nPaid", result.Text);
        Assert.Equal(new OcrWord("Total", 0.995, 10, 20, 50, 20, 0), result.Words[0]);
        Assert.Equal([0, 0, 1], result.Words.Select(w => w.Line));
        Assert.DoesNotContain("image/webp", client.MediaTypes!);
    }

    [Fact]
    public void Textract_signatures_match_the_aws_sdk()
    {
        var address = new Uri("https://textract.us-east-1.amazonaws.com/");
        var payload = Encoding.UTF8.GetBytes("""{"Document":{"Bytes":"iVBORw0KGgo="}}""");
        const string date = "20261204T120000Z";
        const string signed = "content-type;host;x-amz-date;x-amz-target";
        var canonical = $"POST\n/\n\ncontent-type:application/x-amz-json-1.1\nhost:textract.us-east-1.amazonaws.com\nx-amz-date:{date}\nx-amz-target:Textract.DetectDocumentText\n\n{signed}\n{Convert.ToHexStringLower(SHA256.HashData(payload))}";
        var expected = AWS4Signer.ComputeSignature("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1",
            DateTime.ParseExact(date, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), "textract", signed, canonical);

        var authorization = TextractConnectionType.Client.Authorization(address, payload, date, "us-east-1", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");

        Assert.Equal(expected.ForAuthorizationHeader, authorization);
    }

    [Fact]
    public async Task Textract_maps_its_exceptions_to_step_errors()
    {
        var answer = """{ "__type": "UnrecognizedClientException", "message": "The security token included in the request is invalid." }""";
        var service = new FakeService((_, _) => Json(JsonNode.Parse(answer)!, HttpStatusCode.BadRequest));
        var client = new TextractConnectionType.Client(Context(new TextractConnection.Settings("us-east-1", "AKIAIOSFODNN7EXAMPLE", "secret"), service));

        Assert.Equal("connection_auth_failed", (await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(Image(), CancellationToken.None))).Code);
        answer = """{ "__type": "com.amazonaws.textract#UnsupportedDocumentException", "Message": "Request has unsupported document format" }""";
        var unsupported = await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(Image(), CancellationToken.None));
        Assert.Equal("ocr_unsupported_document", unsupported.Code);
        Assert.Equal("Request has unsupported document format", unsupported.Detail);
        answer = """{ "__type": "ThrottlingException" }""";
        Assert.True((await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(Image(), CancellationToken.None))).Retryable);
    }

    [Fact]
    public async Task Mistral_sends_a_data_url_and_returns_markdown_without_image_links()
    {
        var service = new FakeService((_, _) => Json(JsonNode.Parse("""
            { "model": "mistral-ocr-2512", "pages": [ { "index": 0, "markdown": "# Receipt\n\n![img-0.jpeg](img-0.jpeg)\n\n\n\n| Item | Price |\n|---|---|\n| Tea | 3.00 |", "dimensions": { "dpi": 200, "width": 800, "height": 600 } } ] }
            """)!));
        var client = new MistralOcrConnectionType.Client(Context(new MistralOcrConnection.Settings("mistral-key"), service));

        var result = await client.RecognizeAsync(Image(type: "image/jpeg"), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("https://api.mistral.ai/v1/ocr", request.RequestUri!.ToString());
        Assert.Equal("Bearer mistral-key", request.Headers.Authorization!.ToString());
        var sent = JsonNode.Parse(body!)!;
        Assert.Equal("mistral-ocr-latest", (string?)sent["model"]);
        Assert.Equal("image_url", (string?)sent["document"]!["type"]);
        Assert.Equal("data:image/jpeg;base64," + Convert.ToBase64String(Png), (string?)sent["document"]!["image_url"]);
        Assert.Equal("# Receipt\n\n| Item | Price |\n|---|---|\n| Tea | 3.00 |", result.Text);
        Assert.Equal((800, 600), (result.Width, result.Height));
        Assert.Null(result.Confidence);
    }

    [Fact]
    public async Task LlamaParse_uploads_the_image_with_its_tier_then_polls_for_the_full_text()
    {
        var polls = 0;
        var service = new FakeService((request, _) => request.Method == HttpMethod.Post
            ? Json(new JsonObject { ["id"] = "job-1", ["status"] = "PENDING" })
            : polls++ == 0
                ? Json(new JsonObject { ["job"] = new JsonObject { ["id"] = "job-1", ["status"] = "RUNNING" } })
                : Json(new JsonObject { ["job"] = new JsonObject { ["id"] = "job-1", ["status"] = "COMPLETED" }, ["text_full"] = "Order 48213\nTotal 129.50\n" }));
        var settings = new LlamaParseConnection.Settings("llx-key", LlamaParseRegion.Europe, LlamaParseTier.Agentic);
        var client = new LlamaParseConnectionType.Client(Context(settings, service));

        var result = await client.RecognizeAsync(Image(), CancellationToken.None);

        Assert.Equal(3, service.Requests.Count);
        var (upload, body) = service.Requests[0];
        Assert.Equal("https://api.cloud.eu.llamaindex.ai/api/v2/parse/upload", upload.RequestUri!.ToString());
        Assert.Equal("Bearer llx-key", upload.Headers.Authorization!.ToString());
        Assert.Contains("""{"tier":"agentic","version":"latest"}""", body);
        Assert.Contains("filename=image.png", body);
        Assert.Equal("https://api.cloud.eu.llamaindex.ai/api/v2/parse/job-1?expand=text_full", service.Requests[2].Request.RequestUri!.ToString());
        Assert.Equal("Order 48213\nTotal 129.50", result.Text);
    }

    [Fact]
    public async Task Hosted_engines_refuse_oversized_images_before_sending_them()
    {
        var service = new FakeService((_, _) => throw new InvalidOperationException("Nothing should be sent."));
        var client = new TextractConnectionType.Client(Context(new TextractConnection.Settings("us-east-1", "AKIAIOSFODNN7EXAMPLE", "secret"), service));
        var big = new OcrRequest(new MemoryStream(), "image/png", TextractConnection.MaxImageBytes + 1, [], OcrPreset.Auto, "key");

        var e = await Assert.ThrowsAsync<NodeException>(() => client.RecognizeAsync(big, CancellationToken.None));

        Assert.Equal("ocr_image_too_large", e.Code);
        Assert.Equal(ExternalOutcome.NotSent, e.Outcome);
        Assert.Empty(service.Requests);
    }

    [Fact]
    public void Only_engines_with_the_languages_feature_take_a_step_language()
    {
        var node = new ExtractTextNode();

        Assert.Empty(node.ConnectionFeaturesFor("connection", new JsonObject()));
        Assert.Equal([TextRecognition.Languages], node.ConnectionFeaturesFor("connection", new JsonObject { ["language"] = "deu" }));
        Assert.Equal([TextRecognition.Preprocessing, TextRecognition.Languages], node.ConnectionFeaturesFor("connection", new JsonObject { ["language"] = "deu", ["scale"] = 2 }));
        Assert.Contains(TextRecognition.Languages, new AvenvailOcrConnection().Provides.Single().Features!);
        Assert.Empty(new MistralOcrConnection().Provides.Single().Features!);
    }

    private sealed class FakeChat(AiChatResponse answer, string? model = "vision-model", AiDefaults? defaults = null) : IAiChatClient
    {
        public AiChatRequest? Sent { get; private set; }

        public AiDefaults Defaults => defaults ?? new(model, MaxOutputTokens: 8_000);

        public Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct) => throw new NotSupportedException();

        public IReadOnlyList<AiModelFeature> Infer(string model) => [];

        public Task<AiChatResponse> CompleteAsync(AiChatRequest request, CancellationToken ct)
        {
            Sent = request;
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public async Task Ai_connections_transcribe_with_the_default_model_within_the_server_limits()
    {
        var chat = new FakeChat(new AiChatResponse("```text\nTotal 12.50\n```", AiFinish.Complete, new AiUsage(10, 5)));
        var client = new AiVisionOcrClient(chat, new Dictionary<string, IReadOnlyList<string>>(), new AiLimits());

        var result = await client.RecognizeAsync(Image(), CancellationToken.None);

        Assert.Equal("Total 12.50", result.Text);
        Assert.Equal("vision-model", chat.Sent!.Model);
        Assert.Equal(8_000, chat.Sent.Generation.MaxOutputTokens);
        Assert.Null(chat.Sent.Generation.Temperature);
        var capped = new AiVisionOcrClient(chat, new Dictionary<string, IReadOnlyList<string>>(), new AiLimits { MaxOutputTokens = 4_096 });
        Assert.Equal("ai_limit_exceeded", Assert.Throws<NodeException>(() => capped.Request(Image(), [1])).Code);

        var ok = new AiChatResponse("Total", AiFinish.Complete, new AiUsage(10, 5));
        var budgeted = new FakeChat(ok, defaults: new AiDefaults("vision-model") { TokenBudget = true });
        Assert.Equal(AiVisionOcrClient.BudgetOutputTokens, new AiVisionOcrClient(budgeted, new Dictionary<string, IReadOnlyList<string>>(), new AiLimits()).Request(Image(), [1]).Generation.MaxOutputTokens);
        var unbudgeted = new FakeChat(ok, defaults: new AiDefaults("vision-model"));
        Assert.Null(new AiVisionOcrClient(unbudgeted, new Dictionary<string, IReadOnlyList<string>>(), new AiLimits()).Request(Image(), [1]).Generation.MaxOutputTokens);
        Assert.IsType<AiPart.Image>(Assert.Single(chat.Sent.Input));
        Assert.Equal("", AiVisionOcrClient.Clean(" [No text] "));

        var cut = new AiVisionOcrClient(new FakeChat(new AiChatResponse("Total", AiFinish.Length, new AiUsage(10, 5))), new Dictionary<string, IReadOnlyList<string>>(), new AiLimits());
        Assert.Equal("ai_output_truncated", (await Assert.ThrowsAsync<NodeException>(() => cut.RecognizeAsync(Image(), CancellationToken.None))).Code);
        Assert.DoesNotContain("image/gif", cut.MediaTypes!);
        Assert.DoesNotContain(OcrMediaTypes.Pdf, cut.MediaTypes!);
    }

    [Fact]
    public async Task Ai_connections_that_take_pdfs_transcribe_them_as_documents()
    {
        var chat = new FakeChat(new AiChatResponse("Page one\n\nPage two", AiFinish.Complete, new AiUsage(10, 5)));
        var client = new AiVisionOcrClient(chat, new Dictionary<string, IReadOnlyList<string>>(), new AiLimits(), AiVisionOcrClient.Pdf);

        var result = await client.RecognizeAsync(Document(), CancellationToken.None);

        Assert.Equal("Page one\n\nPage two", result.Text);
        Assert.Contains(OcrMediaTypes.Pdf, client.MediaTypes!);
        Assert.Equal(AiVisionOcrClient.DocumentInstructions, chat.Sent!.Instructions);
        var document = Assert.IsType<AiPart.Document>(Assert.Single(chat.Sent.Input));
        Assert.Equal(OcrMediaTypes.Pdf, document.MediaType);
        Assert.Equal(Pdf, document.Data);

        var anthropic = AnthropicClient.Body(chat.Sent)["messages"]![0]!["content"]![0]!;
        Assert.Equal("document", (string?)anthropic["type"]);
        Assert.Equal("application/pdf", (string?)anthropic["source"]!["media_type"]);
        Assert.Equal(Convert.ToBase64String(Pdf), (string?)anthropic["source"]!["data"]);
        var gemini = GeminiClient.Body(chat.Sent)["contents"]![0]!["parts"]![0]!["inlineData"]!;
        Assert.Equal("application/pdf", (string?)gemini["mimeType"]);
    }
}
