namespace DBPilot.Domain.Entities;

public record FunctionInfo(
    string Schema,
    string Name,
    string ReturnType,
    string IdentityArguments = "",
    string Language = "",
    string Signature = "",
    IReadOnlyList<string>? ArgumentTypes = null,
    int DefaultArgumentCount = 0,
    bool IsVariadic = false);
