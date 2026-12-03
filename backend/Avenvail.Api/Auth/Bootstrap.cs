using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>
/// Holds the one-time secret that authorizes first-run setup. It exists only while the
/// installation has no users, and setup runs one attempt at a time.
/// </summary>
public sealed class Bootstrap(IOptions<AvenvailOptions> options, ILogger<Bootstrap> logger)
{
    public const string FileName = "bootstrap-secret";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _secret;
    private string? _generatedFile;

    public bool Required => _secret is not null;

    public SemaphoreSlim Gate => _gate;

    public void Initialize(AvenvailDbContext db, string dataDir)
    {
        if (db.Users.Any())
        {
            _secret = null;
            DeleteGeneratedFile(Path.Combine(dataDir, FileName));
            return;
        }

        var o = options.Value;
        if (o.BootstrapSecret.Length > 0)
        {
            _secret = o.BootstrapSecret;
        }
        else if (o.BootstrapSecretFile.Length > 0)
        {
            _secret = File.ReadAllText(o.BootstrapSecretFile).Trim();
            if (_secret.Length < 16)
            {
                throw new InvalidOperationException("Avenvail:BootstrapSecretFile must contain at least 16 characters.");
            }
        }
        else
        {
            _generatedFile = Path.Combine(dataDir, FileName);
            if (File.Exists(_generatedFile))
            {
                _secret = File.ReadAllText(_generatedFile).Trim();
            }
            else
            {
                _secret = SecretTokens.Generate();
                var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using var writer = new StreamWriter(_generatedFile, fileOptions);
                writer.WriteLine(_secret);
            }
        }

        logger.LogWarning("Avenvail has no administrator yet. Open the site and complete setup with the bootstrap secret{Source}.",
            _generatedFile is null ? " you configured" : $" stored in {_generatedFile}");
    }

    public bool Matches(string presented) => _secret is { } secret && SecretTokens.FixedTimeEquals(presented, secret);

    public void Complete()
    {
        _secret = null;
        if (_generatedFile is not null)
        {
            DeleteGeneratedFile(_generatedFile);
        }
    }

    private static void DeleteGeneratedFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
