namespace DBPilot.Domain.Entities;

/// <summary>
/// User-defined type (composite, enum or range). Named to avoid colliding with
/// System.Reflection.TypeInfo.
/// </summary>
public record UserTypeInfo(string Schema, string Name, string Category, string? Definition = null, string? Owner = null);
