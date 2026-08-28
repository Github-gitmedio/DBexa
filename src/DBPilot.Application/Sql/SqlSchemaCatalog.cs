using DBPilot.Domain.Entities;

namespace DBPilot.Application.Sql;

public sealed record SqlSchemaCatalog(
    IReadOnlyList<TableInfo> Tables,
    IReadOnlyList<ViewInfo> Views,
    IReadOnlyList<FunctionInfo> Functions,
    IReadOnlyList<ProcedureInfo> Procedures);
