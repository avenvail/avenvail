namespace Avenvail.Ocr.Worker.Tests;

/// <summary>Skipped where Tesseract isn't installed, such as on Windows. CI and the worker's image have it.</summary>
public static class Installed
{
    public static readonly bool Tesseract = OperatingSystem.IsLinux()
        && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(dir => File.Exists(Path.Combine(dir, "tesseract")));

    public const string Skip = "Tesseract isn't installed.";
}

public sealed class TesseractFactAttribute : FactAttribute
{
    public TesseractFactAttribute()
    {
        if (!Installed.Tesseract)
        {
            Skip = Installed.Skip;
        }
    }
}

public sealed class TesseractTheoryAttribute : TheoryAttribute
{
    public TesseractTheoryAttribute()
    {
        if (!Installed.Tesseract)
        {
            Skip = Installed.Skip;
        }
    }
}
