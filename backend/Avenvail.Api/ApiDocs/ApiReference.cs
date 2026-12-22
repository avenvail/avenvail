using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Avenvail.Api.Security;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.ApiDocs;

/// <summary>Problem Details as every error response carries them.</summary>
public sealed class Problem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Type { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Title { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Status { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Detail { get; init; }
    public required string Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonObject? Args { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TraceId { get; init; }
}

/// <summary>Marks an endpoint whose shape may change without notice.</summary>
public sealed class ExperimentalApi;

/// <summary>The values a string property (or each item of a string list) can take, listed as an enum in the API description.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ApiValuesAttribute : Attribute
{
    private readonly string[]? _values;
    private readonly Type? _type;

    public ApiValuesAttribute(params string[] values) => _values = values;

    /// <summary>An enum's names in snake_case (or kebab-case with <see cref="KebabCase"/>), or a static class's string constants.</summary>
    public ApiValuesAttribute(Type type) => _type = type;

    public bool KebabCase { get; set; }

    public IReadOnlyList<string> Values => _values ?? (_type!.IsEnum
        ? [.. Enum.GetNames(_type).Select((KebabCase ? JsonNamingPolicy.KebabCaseLower : JsonNamingPolicy.SnakeCaseLower).ConvertName)]
        : [.. _type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)]);
}

/// <summary>
/// The OpenAPI description, generated from the endpoints at build time into docs-site/public/openapi.json
/// and served by each instance at <c>/api/openapi.json</c>.
/// </summary>
public static partial class ApiReference
{
    public const string Path = "/api/openapi.json";
    public const string TokenScheme = "token";
    public const string SessionScheme = "session";

    public static bool IsBuildTimeGeneration => Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

    public static TBuilder Experimental<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ExperimentalApi());

    public static RouteHandlerBuilder ProducesFile(this RouteHandlerBuilder builder, string contentType = "application/octet-stream") =>
        builder.Produces(StatusCodes.Status200OK, typeof(Stream), contentType);

    /// <summary>Documents a body the handler reads itself. Unlike Accepts, it doesn't restrict the request's content type.</summary>
    public static RouteHandlerBuilder WithRequestBody<TBody>(this RouteHandlerBuilder builder, string contentType)
    {
        DeclaredRequestBodies.TryAdd(typeof(TBody), 0);
        return builder.AddOpenApiOperationTransformer(async (operation, context, ct) =>
        {
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    [contentType] = new() { Schema = await context.GetOrCreateSchemaAsync(typeof(TBody), null, ct) },
                },
            };
        });
    }

    public static RouteHandlerBuilder WithParameter(this RouteHandlerBuilder builder, ParameterLocation location, string name, string description, bool required = false, string? format = null) =>
        builder.AddOpenApiOperationTransformer((operation, _, _) =>
        {
            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = name,
                In = location,
                Required = required,
                Description = description,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = format },
            });
            return Task.CompletedTask;
        });

    private static readonly (string Prefix, string Tag)[] TagsByPath =
    [
        ("/api/v1/uploads/", "Quarantine"),
        ("/api/v1/uploads", "Uploads"),
        ("/api/v1/upload-sessions", "Uploads"),
        ("/api/v1/files/bulk", "Files"),
        ("/api/v1/files/{id}/shares", "Shares"),
        ("/api/v1/files/{fileId}/tags", "Tags"),
        ("/api/v1/files/{fileId}/fields", "Fields"),
        ("/api/v1/files/{fileId}/attachments", "Attachments"),
        ("/api/v1/files", "Files"),
        ("/api/v1/folders", "Folders"),
        ("/api/v1/tags", "Tags"),
        ("/api/v1/fields", "Fields"),
        ("/api/v1/trash", "Trash"),
        ("/api/v1/shares", "Shares"),
        ("/api/v1/upload-links", "Shares"),
        ("/api/v1/short-links", "Shares"),
        ("/api/v1/workflow-runs", "Workflow runs"),
        ("/api/v1/workflow", "Workflows"),
        ("/api/v1/hooks", "Workflows"),
        ("/api/v1/quarantine", "Quarantine"),
        ("/api/v1/connection", "Connections"),
        ("/api/v1/imports", "Imports"),
        ("/api/v1/watched-folders", "Watched folders"),
        ("/api/v1/events", "Live updates"),
        ("/api/v1/auth/login/two-factor", "Two-factor and passkeys"),
        ("/api/v1/auth/passkey", "Two-factor and passkeys"),
        ("/api/v1/time-zones", "Account"),
        ("/api/v1/account/time-zone", "Account"),
        ("/api/v1/account/", "Two-factor and passkeys"),
        ("/api/v1/auth/me", "Account"),
        ("/api/v1/auth/sso", "Single sign-on"),
        ("/api/v1/account-setup/sso", "Single sign-on"),
        ("/api/v1/auth", "Sign-in"),
        ("/api/v1/account-setup", "Sign-in"),
        ("/api/v1/setup", "Sign-in"),
        ("/api/v1/tokens", "API tokens"),
        ("/api/v1/assistant", "AI assistants"),
        ("/api/v1/oauth", "AI assistants"),
        ("/api/v1/users", "Users"),
        ("/api/v1/instance", "Instance"),
        ("/api/v1/processing", "Instance"),
        ("/api/v1/transcription", "Instance"),
        ("/api/v1/jobs", "Instance"),
        ("/api/v1", "Other"),
    ];

    private static readonly string[] TagOrder =
    [
        "Uploads", "Files", "Folders", "Tags", "Fields", "Attachments", "Shares", "Trash", "Workflows", "Workflow runs", "Quarantine",
        "Connections", "Imports", "Watched folders", "Live updates", "Account", "Sign-in", "Two-factor and passkeys", "Single sign-on", "API tokens", "AI assistants", "Users", "Instance", "Other",
    ];

    /// <summary>Endpoints for the dashboard only, kept documented for the app and its tests but never published.</summary>
    public const string InternalDocument = "internal";

    /// <summary>
    /// The published document lists only what an API token can call. The internal one, not generated at build
    /// time or served, lists every endpoint.
    /// </summary>
    public static IServiceCollection AddAvenvailApiReference(this IServiceCollection services)
    {
        services.AddOpenApi("v1", o => Configure(o, d => IsApi(d) && IsTokenCallable(d)));
        services.AddOpenApi(InternalDocument, o => Configure(o, IsApi));
        return services;
    }

    private static void Configure(OpenApiOptions o, Func<Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription, bool> include)
    {
        o.ShouldInclude = include;
        o.CreateSchemaReferenceId = SchemaId;
        o.AddSchemaTransformer(DescribeSchema);
        o.AddDocumentTransformer(DescribeDocument);
        o.AddOperationTransformer(DescribeOperation);
    }

    private static bool IsApi(Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription d) =>
        d.RelativePath?.StartsWith("api/v1/", StringComparison.Ordinal) == true;

    private static bool IsTokenCallable(Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription d)
    {
        var metadata = d.ActionDescriptor.EndpointMetadata;
        var authorize = metadata.OfType<IAuthorizeData>().ToList();
        return authorize.Count > 0 && !metadata.OfType<IAllowAnonymous>().Any() &&
            !authorize.Any(a => a.Policy is AuthPolicies.Session or AuthPolicies.Admin);
    }

    public static void MapAvenvailApiReference(this IEndpointRouteBuilder app) =>
        app.MapOpenApi(Path).AllowAnonymous();

    private static readonly Lazy<HashSet<string>> AmbiguousNames = new(() =>
    [
        .. AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name?.StartsWith("Avenvail", StringComparison.Ordinal) == true)
            .SelectMany(a => a.GetTypes())
            .Where(t => t.IsNested && !t.IsCompilerGenerated())
            .GroupBy(t => t.Name)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key),
    ]);

    private static string? SchemaId(JsonTypeInfo info)
    {
        var id = OpenApiOptions.CreateDefaultSchemaReferenceId(info);
        if (id is null || info.Type.DeclaringType is not { } outer || !AmbiguousNames.Value.Contains(info.Type.Name))
        {
            return id;
        }
        var prefix = outer.Name.Replace("ApiEndpoints", "", StringComparison.Ordinal).Replace("Endpoints", "", StringComparison.Ordinal);
        return id.StartsWith(prefix, StringComparison.Ordinal) ? id : prefix + id;
    }

    private static bool IsCompilerGenerated(this Type type) => type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false);

    // Numbers are read from strings too, but clients should send and expect plain numbers. Plugin enums are
    // only serialized through WorkflowJson, which writes them as kebab-case strings.
    private static readonly ConcurrentDictionary<Type, byte> DeclaredRequestBodies = new();
    private static HashSet<Type>? _requestTypes;

    /// <summary>Types a request body can contain. Their properties with defaults may be left out.</summary>
    private static HashSet<Type> RequestTypes(IServiceProvider services)
    {
        if (_requestTypes is { } known)
        {
            return known;
        }
        var types = new HashSet<Type>();
        var pending = new Stack<Type>(services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items
            .SelectMany(g => g.Items).SelectMany(d => d.ParameterDescriptions)
            .Where(p => p.Source == BindingSource.Body || p.Source == BindingSource.Form).Select(p => p.Type)
            .Concat(DeclaredRequestBodies.Keys));
        while (pending.TryPop(out var type))
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsArray)
            {
                pending.Push(type.GetElementType()!);
            }
            else if (type.IsGenericType)
            {
                type.GetGenericArguments().ToList().ForEach(pending.Push);
            }
            else if (type.Assembly.GetName().Name?.StartsWith("Avenvail", StringComparison.Ordinal) == true && types.Add(type))
            {
                type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.PropertyType).ToList().ForEach(pending.Push);
            }
        }
        return _requestTypes = types;
    }

    /// <summary>
    /// Responses always carry every property, null or not, unless it is marked JsonIgnore. Requests may leave out
    /// any property that can be null.
    /// </summary>
    private static void RequireWrittenProperties(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        if (context.JsonTypeInfo.Kind != JsonTypeInfoKind.Object || schema.Properties is not { Count: > 0 } properties)
        {
            return;
        }
        if (RequestTypes(context.ApplicationServices).Contains(context.JsonTypeInfo.Type))
        {
            var nullable = context.JsonTypeInfo.Properties
                .Where(p => p.IsSetNullable || Nullable.GetUnderlyingType(p.PropertyType) is not null)
                .Select(p => p.Name).ToHashSet();
            schema.Required = schema.Required is null ? null : new HashSet<string>(schema.Required.Where(k => !nullable.Contains(k)));
            return;
        }
        var written = context.JsonTypeInfo.Properties
            .Where(p => p.AttributeProvider?.IsDefined(typeof(JsonIgnoreAttribute), false) != true)
            .Select(p => p.Name).ToHashSet();
        schema.Required = new HashSet<string>(properties.Keys.Where(k => written.Contains(k) || schema.Required?.Contains(k) == true));
    }

    private static Task DescribeSchema(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken ct)
    {
        RequireWrittenProperties(schema, context);
        if (context.JsonPropertyInfo?.AttributeProvider?.GetCustomAttributes(typeof(ApiValuesAttribute), false).FirstOrDefault() is ApiValuesAttribute values)
        {
            var target = schema.Type?.HasFlag(JsonSchemaType.Array) == true && schema.Items is OpenApiSchema items ? items : schema;
            target.Enum = [.. values.Values.Select(v => (JsonNode)v)];
            if (target.Type?.HasFlag(JsonSchemaType.Null) == true)
            {
                target.Enum.Add(null!);
            }
            return Task.CompletedTask;
        }
        var clr = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
        if (clr.IsEnum && clr.Assembly == typeof(WorkflowJson).Assembly)
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = null;
            schema.Enum = [.. Enum.GetNames(clr).Select(n => (JsonNode)JsonNamingPolicy.KebabCaseLower.ConvertName(n))];
            return Task.CompletedTask;
        }
        if (schema.Type is { } type && type.HasFlag(JsonSchemaType.String) && (type.HasFlag(JsonSchemaType.Integer) || type.HasFlag(JsonSchemaType.Number)))
        {
            schema.Type = type & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
        return Task.CompletedTask;
    }

    private static async Task DescribeDocument(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken ct)
    {
        document.Info = new OpenApiInfo
        {
            Title = "Avenvail API",
            Version = "v1",
            Description = "The HTTP API of a self-hosted Avenvail instance. Requests go to your own instance, for example "
                + "`https://files.example.com/api/v1/files`. Every endpoint here accepts an API token as "
                + "`Authorization: Bearer avn_...` with the listed scope. The web app also uses internal endpoints that "
                + "aren't listed: they need a signed-in browser session and may change in any release.",
            License = new OpenApiLicense { Name = "AGPL-3.0-or-later", Identifier = "AGPL-3.0-or-later" },
        };
        document.ExternalDocs = new OpenApiExternalDocs { Description = "Using the API", Url = new Uri("https://docs.avenvail.dev/reference/api") };
        document.Servers =
        [
            new OpenApiServer
            {
                Url = "{instance}",
                Description = "Your Avenvail instance",
                Variables = new Dictionary<string, OpenApiServerVariable>
                {
                    ["instance"] = new() { Default = "https://files.example.com", Description = "The base URL of your instance." },
                },
            },
        ];
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            [TokenScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = "An API token created under Settings > API tokens, sent as `Authorization: Bearer avn_...`. "
                    + "Each token has scopes: `upload:create`, `files:read`, `files:write` and `shares:create`.",
            },
            [SessionScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Cookie,
                Name = "avenvail_session",
                Description = "The dashboard's session cookie. Requests other than GET and HEAD must also come from the instance's own origin and send `X-Avenvail-Request: 1`.",
            },
        };
        document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        document.Components.Schemas[nameof(Problem)] = await context.GetOrCreateSchemaAsync(typeof(Problem), null, ct);
        var used = document.Paths.Values.SelectMany(p => p.Operations?.Values.AsEnumerable() ?? []).SelectMany(o => o.Tags?.AsEnumerable() ?? []).Select(t => t.Name).ToHashSet();
        document.Tags = new HashSet<OpenApiTag>(TagOrder.Where(used.Contains).Select(t => new OpenApiTag { Name = t }));
    }

    private static Task DescribeOperation(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        var description = context.Description;
        var metadata = description.ActionDescriptor.EndpointMetadata;
        var path = "/" + RouteConstraint().Replace(description.RelativePath ?? "", "{$1}");
        if (metadata.OfType<MethodInfo>().FirstOrDefault() is { } handler && HandlerSummary(handler) is { } summary)
        {
            operation.Description = summary;
        }
        MarkNullableQueryParametersOptional(operation, description);
        var tag = TagsByPath.First(t => path.StartsWith(t.Prefix, StringComparison.Ordinal)).Tag;
        operation.Tags = new HashSet<OpenApiTagReference> { new(tag, context.Document) };

        if (metadata.OfType<ExperimentalApi>().Any())
        {
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            operation.Extensions["x-scalar-stability"] = new JsonNodeExtension(JsonValue.Create("experimental"));
            operation.Description = "**Experimental.** This endpoint may change or disappear in any release." + (operation.Description is null ? "" : "\n\n" + operation.Description);
        }

        var authorize = metadata.OfType<IAuthorizeData>().ToList();
        if (authorize.Count == 0 || metadata.OfType<IAllowAnonymous>().Any())
        {
            AddProblem(operation, "default", "Problem Details with a stable `code`.");
            return Task.CompletedTask;
        }

        var policies = authorize.Select(a => a.Policy).OfType<string>().ToList();
        var sessionOnly = policies.Contains(AuthPolicies.Session) || policies.Contains(AuthPolicies.Admin);
        var scopes = policies.Select(p => p switch
        {
            AuthPolicies.Upload => AvenvailClaims.UploadCreate,
            AuthPolicies.FilesRead => AvenvailClaims.FilesRead,
            AuthPolicies.FilesWrite => AvenvailClaims.FilesWrite,
            AuthPolicies.SharesCreate => AvenvailClaims.SharesCreate,
            _ => null,
        }).OfType<string>().ToList();
        operation.Security = [];
        if (!sessionOnly)
        {
            operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(TokenScheme, context.Document)] = scopes });
        }
        operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(SessionScheme, context.Document)] = [] });

        var access = policies.Contains(AuthPolicies.Admin) ? "Dashboard session only, for administrators; API tokens are refused."
            : sessionOnly ? "Dashboard session only; API tokens are refused."
            : scopes.Count > 0 ? $"API token with the `{string.Join("`, `", scopes)}` scope, or a dashboard session."
            : "Any API token or a dashboard session.";
        operation.Description = operation.Description is null ? access : operation.Description + "\n\n" + access;

        AddProblem(operation, "401", "Not signed in, or the token is missing or revoked.");
        AddProblem(operation, "403", "The session or token may not do this.");
        AddProblem(operation, "default", "Problem Details with a stable `code`.");
        return Task.CompletedTask;
    }

    /// <summary>The Request Delegate Generator reports nullable array query parameters as required.</summary>
    private static void MarkNullableQueryParametersOptional(OpenApiOperation operation, Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription description)
    {
        var nullability = new NullabilityInfoContext();
        foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>().Where(p => p is { In: ParameterLocation.Query, Required: true }))
        {
            var info = description.ParameterDescriptions
                .FirstOrDefault(d => d.Name == parameter.Name)?.ParameterDescriptor is Microsoft.AspNetCore.Mvc.Infrastructure.IParameterInfoParameterDescriptor { ParameterInfo: { } p } ? p : null;
            if (info is not null && nullability.Create(info).ReadState == NullabilityState.Nullable)
            {
                parameter.Required = false;
            }
        }
    }

    private static readonly Lazy<Dictionary<string, string>> HandlerDocs = new(() =>
    {
        var path = System.IO.Path.ChangeExtension(typeof(ApiReference).Assembly.Location, ".xml");
        if (!File.Exists(path))
        {
            return [];
        }
        var docs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in XDocument.Load(path).Descendants("member"))
        {
            var name = (string?)member.Attribute("name");
            if (name is null || !name.StartsWith("M:", StringComparison.Ordinal) || member.Element("summary") is not { } summary)
            {
                continue;
            }
            var key = name[2..].Split('(')[0];
            var text = string.Concat(summary.Nodes().Select(n => n switch
            {
                XElement { Name.LocalName: "c" or "paramref" or "typeparamref" } e => $"`{(string?)e.Attribute("name") ?? e.Value}`",
                XElement { Name.LocalName: "see" } e => ((string?)e.Attribute("cref") ?? e.Value).Split('.', ':')[^1],
                XElement e => e.Value,
                _ => n.ToString(),
            }));
            docs.TryAdd(key, Whitespace().Replace(System.Net.WebUtility.HtmlDecode(text), " ").Trim());
        }
        return docs;
    });

    private static string? HandlerSummary(MethodInfo method) =>
        method.DeclaringType?.FullName is { } type && HandlerDocs.Value.TryGetValue($"{type.Replace('+', '.')}.{method.Name}", out var text) ? text : null;

    [GeneratedRegex(@"\{(\w+):[^}]+\}")]
    private static partial Regex RouteConstraint();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static void AddProblem(OpenApiOperation operation, string status, string text)
    {
        operation.Responses ??= [];
        if (operation.Responses.ContainsKey(status))
        {
            return;
        }
        operation.Responses[status] = new OpenApiResponse
        {
            Description = text,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/problem+json"] = new() { Schema = new OpenApiSchemaReference(nameof(Problem)) },
            },
        };
    }
}
