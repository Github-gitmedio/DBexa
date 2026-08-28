using System.Text;
using DBPilot.Domain.Entities;

namespace DBPilot.Application.Scripting;

public sealed class PostgresTableScriptGenerator : ITableScriptGenerator
{
    public string GenerateCreateScript(DatabaseTable table)
    {
        var schema = table.Schema.Value;
        var name = table.Name.Value;
        var qualifiedName = $"{DdlIdentifier(schema)}.{DdlIdentifier(name)}";

        var script = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(table.ParentSchema) &&
            !string.IsNullOrWhiteSpace(table.ParentTable) &&
            !string.IsNullOrWhiteSpace(table.PartitionBoundDefinition))
        {
            script.Append("CREATE TABLE ").Append(qualifiedName)
                .Append(" PARTITION OF ").Append(DdlIdentifier(table.ParentSchema)).Append('.').Append(DdlIdentifier(table.ParentTable));
            if (table.Constraints.Count > 0)
            {
                script.AppendLine("(");
                script.AppendLine(string.Join(",\n", table.Constraints.Select(constraint => "  " + FormatConstraintDefinition(constraint))));
                script.Append(')');
            }
            script.Append(' ').Append(table.PartitionBoundDefinition);
            AppendTablespace(script, table);
            script.AppendLine(";");
        }
        else
        {
            var createKeyword = table.Kind == "ForeignTable"
                ? "CREATE FOREIGN TABLE"
                : table.Persistence switch
                {
                    "Unlogged" => "CREATE UNLOGGED TABLE",
                    "Temporary" => "CREATE TEMPORARY TABLE",
                    _ => "CREATE TABLE"
                };

            script.Append(createKeyword).Append(' ').Append(qualifiedName).AppendLine(" (");

            var lines = new List<string>();
            lines.AddRange(table.Columns.OrderBy(c => c.OrdinalPosition).Select(FormatColumnDefinition));
            lines.AddRange(table.Constraints.Select(FormatConstraintDefinition));

            script.AppendLine(string.Join(",\n", lines.Select(l => "  " + l)));
            script.Append(')');

            if (table.Kind == "ForeignTable")
            {
                if (!string.IsNullOrWhiteSpace(table.ForeignServer))
                    script.Append(" SERVER ").Append(DdlIdentifier(table.ForeignServer));
                if (!string.IsNullOrWhiteSpace(table.ForeignOptionsDefinition))
                    script.Append(" OPTIONS (").Append(table.ForeignOptionsDefinition).Append(')');
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(table.PartitionKeyDefinition))
                    script.Append(" PARTITION BY ").Append(table.PartitionKeyDefinition);
                AppendTablespace(script, table);
            }

            script.AppendLine(";");
        }

        // Indexes that merely back a PK/UNIQUE constraint are already implied by the
        // constraint clause above and would otherwise be emitted (and fail) twice.
        var standaloneIndexes = table.Indexes.Where(i => table.Constraints.All(c => c.Name != i.Name));
        foreach (var index in standaloneIndexes)
        {
            script.AppendLine();
            if (!string.IsNullOrWhiteSpace(index.Definition))
                script.Append(index.Definition!.TrimEnd(';')).Append(';');
            else
                script.Append(index.IsUnique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ")
                    .Append(DdlIdentifier(index.Name)).Append(" ON ").Append(qualifiedName)
                    .Append(" USING ").Append(index.AccessMethod)
                    .Append(" (").Append(string.Join(", ", index.Columns.Select(DdlIdentifier))).Append(");");

            if (!string.IsNullOrWhiteSpace(index.Comment))
            {
                script.AppendLine();
                script.Append("COMMENT ON INDEX ").Append(DdlIdentifier(schema)).Append('.').Append(DdlIdentifier(index.Name))
                    .Append(" IS ").Append(QuoteLiteral(index.Comment!)).Append(';');
            }
        }

        if (!string.IsNullOrWhiteSpace(table.Comment))
        {
            script.AppendLine();
            script.Append("COMMENT ON TABLE ").Append(qualifiedName).Append(" IS ").Append(QuoteLiteral(table.Comment)).Append(';');
        }

        foreach (var column in table.Columns.Where(c => !string.IsNullOrWhiteSpace(c.Comment)))
        {
            script.AppendLine();
            script.Append("COMMENT ON COLUMN ").Append(qualifiedName).Append('.').Append(DdlIdentifier(column.Name))
                .Append(" IS ").Append(QuoteLiteral(column.Comment!)).Append(';');
        }

        foreach (var constraint in table.Constraints.Where(constraint => !string.IsNullOrWhiteSpace(constraint.Comment)))
        {
            script.AppendLine();
            script.Append("COMMENT ON CONSTRAINT ").Append(DdlIdentifier(constraint.Name)).Append(" ON ")
                .Append(qualifiedName).Append(" IS ").Append(QuoteLiteral(constraint.Comment!)).Append(';');
        }

        foreach (var trigger in table.Triggers)
        {
            if (string.IsNullOrWhiteSpace(trigger.Definition)) continue;
            script.AppendLine().AppendLine();
            script.Append(trigger.Definition.TrimEnd().TrimEnd(';')).Append(';');
            if (!string.IsNullOrWhiteSpace(trigger.Comment))
            {
                script.AppendLine().AppendLine();
                script.Append("COMMENT ON TRIGGER ").Append(DdlIdentifier(trigger.Name.Value)).Append(" ON ")
                    .Append(qualifiedName).Append(" IS ").Append(QuoteLiteral(trigger.Comment!)).Append(';');
            }
        }

        if (!string.IsNullOrWhiteSpace(table.Owner))
        {
            script.AppendLine();
            script.Append(table.Kind == "ForeignTable" ? "ALTER FOREIGN TABLE " : "ALTER TABLE ")
                .Append(qualifiedName).Append(" OWNER TO ").Append(DdlIdentifier(table.Owner)).Append(';');
        }

        if (table.RowSecurityEnabled)
        {
            script.AppendLine();
            script.Append("ALTER TABLE ").Append(qualifiedName).Append(" ENABLE ROW LEVEL SECURITY;");
        }

        if (table.RowSecurityForced)
        {
            script.AppendLine();
            script.Append("ALTER TABLE ").Append(qualifiedName).Append(" FORCE ROW LEVEL SECURITY;");
        }

        foreach (var policy in table.Policies)
        {
            script.AppendLine().AppendLine();
            script.Append("CREATE POLICY ").Append(DdlIdentifier(policy.Name)).Append(" ON ").Append(qualifiedName)
                .Append(" AS ").Append(policy.IsPermissive ? "PERMISSIVE" : "RESTRICTIVE")
                .Append(" FOR ").Append(policy.Command).Append(" TO ")
                .Append(string.Join(", ", policy.Roles.Select(role =>
                    role.Equals("PUBLIC", StringComparison.OrdinalIgnoreCase) ? "PUBLIC" : DdlIdentifier(role))));
            if (!string.IsNullOrWhiteSpace(policy.UsingExpression))
                script.Append(" USING (").Append(policy.UsingExpression).Append(')');
            if (!string.IsNullOrWhiteSpace(policy.CheckExpression))
                script.Append(" WITH CHECK (").Append(policy.CheckExpression).Append(')');
            script.Append(';');
        }

        return script.ToString().TrimEnd();
    }

    public string GenerateSelectScript(DatabaseTable table) =>
        $"SELECT * FROM {Quote(table.Schema.Value)}.{Quote(table.Name.Value)};";

    public string GenerateInsertScript(DatabaseTable table)
    {
        var qualifiedName = $"{Quote(table.Schema.Value)}.{Quote(table.Name.Value)}";
        var columns = table.Columns
            .Where(c => string.IsNullOrWhiteSpace(c.GeneratedExpression) && !c.IsIdentity)
            .OrderBy(c => c.OrdinalPosition)
            .ToList();
        if (columns.Count == 0)
            return $"INSERT INTO {qualifiedName} DEFAULT VALUES;";
        var columnList = string.Join(", ", columns.Select(c => Quote(c.Name)));
        var placeholders = string.Join(", ", columns.Select(c => $"/* {c.Name} */"));

        return $"INSERT INTO {qualifiedName} ({columnList})\nVALUES ({placeholders});";
    }

    private static string FormatColumnDefinition(DatabaseColumn column) =>
        PostgresColumnFormatter.FormatInlineDefinition(column, minimalIdentifierQuoting: true);

    private static string FormatConstraintDefinition(DatabaseConstraint constraint) =>
        $"CONSTRAINT {DdlIdentifier(constraint.Name)} {constraint.Definition}";

    private static void AppendTablespace(StringBuilder script, DatabaseTable table)
    {
        if (!string.IsNullOrWhiteSpace(table.Tablespace))
            script.Append(" TABLESPACE ").Append(DdlIdentifier(table.Tablespace));
    }

    private static string Quote(string identifier) => PostgresColumnFormatter.Quote(identifier);

    private static string DdlIdentifier(string identifier) => PostgresColumnFormatter.FormatDdlIdentifier(identifier);

    private static string QuoteLiteral(string value) => PostgresColumnFormatter.QuoteLiteral(value);
}
