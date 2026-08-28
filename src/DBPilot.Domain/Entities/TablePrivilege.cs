namespace DBPilot.Domain.Entities;

/// <summary>
/// Un privilegio concedido sobre una tabla a un rol (grantee). Una fila por combinación
/// (grantee, privilegio), tal como lo expone information_schema.role_table_grants.
/// Privilege es el nombre PostgreSQL: SELECT, INSERT, UPDATE, DELETE, TRUNCATE,
/// REFERENCES, TRIGGER.
/// </summary>
public class TablePrivilege
{
    public string Grantee { get; set; } = string.Empty;
    public string Privilege { get; set; } = string.Empty;
    public bool IsGrantable { get; set; }
}
