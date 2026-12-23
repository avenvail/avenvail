using System.Linq.Expressions;
using Avenvail.Api.Data;

namespace Avenvail.Api.Files;

/// <summary>File type categories for the list filter, matched on the detected MIME type.</summary>
public static class FileCategories
{
    public static readonly string[] All = ["image", "video", "audio", "document", "text", "archive", "other"];

    private static readonly Expression<Func<StoredFile, bool>> Image = f => f.MimeType.StartsWith("image/");
    private static readonly Expression<Func<StoredFile, bool>> Video = f => f.MimeType.StartsWith("video/");
    private static readonly Expression<Func<StoredFile, bool>> Audio = f => f.MimeType.StartsWith("audio/");

    private static readonly Expression<Func<StoredFile, bool>> Document = f =>
        f.MimeType == "application/pdf" ||
        f.MimeType == "application/rtf" ||
        f.MimeType == "application/epub+zip" ||
        f.MimeType == ContentTypes.Email ||
        f.MimeType == "application/msword" ||
        f.MimeType == "application/vnd.ms-excel" ||
        f.MimeType == "application/vnd.ms-powerpoint" ||
        f.MimeType.StartsWith("application/vnd.openxmlformats-officedocument.") ||
        f.MimeType.StartsWith("application/vnd.oasis.opendocument.");

    private static readonly Expression<Func<StoredFile, bool>> Text = f =>
        f.MimeType.StartsWith("text/") || f.MimeType == "application/json" || f.MimeType == "application/xml";

    private static readonly Expression<Func<StoredFile, bool>> Archive = f =>
        f.MimeType == "application/zip" ||
        f.MimeType == "application/gzip" ||
        f.MimeType == "application/x-tar" ||
        f.MimeType == "application/x-7z-compressed" ||
        f.MimeType == "application/vnd.rar" ||
        f.MimeType == "application/x-bzip2" ||
        f.MimeType == "application/x-xz" ||
        f.MimeType == "application/zstd";

    private static readonly Expression<Func<StoredFile, bool>>[] Known = [Image, Video, Audio, Document, Text, Archive];

    private static readonly (string Name, Func<StoredFile, bool> Test)[] Compiled =
        [.. All.Select(c => (c, Any([c]).Compile()))];

    /// <summary>The category of a detected MIME type.</summary>
    public static string Of(string mimeType)
    {
        var probe = new StoredFile { DisplayName = "", OriginalName = "", MimeType = mimeType };
        return Compiled.First(c => c.Test(probe)).Name;
    }

    /// <summary>Files in any of the given categories.</summary>
    public static Expression<Func<StoredFile, bool>> Any(IEnumerable<string> categories)
    {
        var parameter = Expression.Parameter(typeof(StoredFile), "f");
        Expression? body = null;
        foreach (var category in categories.Distinct())
        {
            var next = Body(category switch
            {
                "image" => Image,
                "video" => Video,
                "audio" => Audio,
                "document" => Document,
                "text" => Text,
                "archive" => Archive,
                _ => Other(),
            }, parameter);
            body = body is null ? next : Expression.OrElse(body, next);
        }
        return Expression.Lambda<Func<StoredFile, bool>>(body ?? Expression.Constant(true), parameter);
    }

    private static Expression<Func<StoredFile, bool>> Other()
    {
        var parameter = Expression.Parameter(typeof(StoredFile), "f");
        var known = Known.Select(e => Body(e, parameter)).Aggregate(Expression.OrElse);
        return Expression.Lambda<Func<StoredFile, bool>>(Expression.Not(known), parameter);
    }

    private static Expression Body(Expression<Func<StoredFile, bool>> predicate, ParameterExpression parameter) =>
        new Rebind(predicate.Parameters[0], parameter).Visit(predicate.Body);

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
