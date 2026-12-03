namespace GC.Infrastructure;

public sealed record CatalogFilters(string? Name, string? Type, string? Map, string? Author,
    int? Players, string? Label, string? Mod, bool Exact);
