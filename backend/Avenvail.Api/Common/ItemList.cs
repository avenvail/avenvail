namespace Avenvail.Api.Common;

public sealed record ItemList<T>(IReadOnlyList<T> Items);
