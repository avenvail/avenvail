using System.Globalization;
using Microsoft.AspNetCore.Localization;

namespace Avenvail.Api.Sharing;

/// <summary>Strings for the server-rendered share pages, in Resources/Sharing/SharePageStrings.*.resx.</summary>
public sealed class SharePageStrings
{
    public const string DefaultCulture = "en";

    /// <summary>The dashboard's language cookie (frontend nuxt.config i18n.detectBrowserLanguage).</summary>
    public const string LocaleCookie = "avenvail_locale";

    /// <summary>English plus every culture that has a satellite assembly, i.e. a translated .resx.</summary>
    public static readonly CultureInfo[] SupportedCultures = Discover();

    private static CultureInfo[] Discover()
    {
        var satellite = $"{typeof(SharePageStrings).Assembly.GetName().Name}.resources.dll";
        var cultures = new List<CultureInfo> { CultureInfo.GetCultureInfo(DefaultCulture) };
        foreach (var dir in Directory.EnumerateDirectories(AppContext.BaseDirectory))
        {
            if (!File.Exists(Path.Combine(dir, satellite)))
            {
                continue;
            }
            try
            {
                cultures.Add(CultureInfo.GetCultureInfo(Path.GetFileName(dir)));
            }
            catch (CultureNotFoundException)
            {
            }
        }
        return [.. cultures.DistinctBy(c => c.Name)];
    }

    public static RequestLocalizationOptions Options()
    {
        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(DefaultCulture),
            SupportedCultures = SupportedCultures,
            SupportedUICultures = SupportedCultures,
        };
        options.RequestCultureProviders =
        [
            new CustomRequestCultureProvider(ctx => Task.FromResult(
                ctx.Request.Cookies.TryGetValue(LocaleCookie, out var locale) && !string.IsNullOrWhiteSpace(locale)
                    ? new ProviderCultureResult(locale)
                    : null)),
            new AcceptLanguageHeaderRequestCultureProvider(),
        ];
        return options;
    }
}
