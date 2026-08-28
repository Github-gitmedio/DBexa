namespace DBPilot.Domain.Entities;

public record ProcedureInfo(
    string Schema,
    string Name,
    string IdentityArguments = "",
    string Language = "",
    string Signature = "");
