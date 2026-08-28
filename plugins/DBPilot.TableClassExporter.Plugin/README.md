# DBPilot.TableClassExporter.Plugin

Plugin de referencia completo para DBPilot. Genera una clase C# nullable a partir de las columnas de una tabla o de un resultado SQL.

## Qué demuestra

- Metadatos con `DBPilotPluginAttribute`.
- Registro de exportador mediante `ExporterDescriptor`.
- Registro de una acción visual declarativa mediante `PluginVisualActionDescriptor`.
- Ubicación en `TableDataToolbar` y `ResultsToolbar`.
- Ícono `LanguageCsharp`, título, tooltip y orden definidos por el plugin.
- Conversión de tipos PostgreSQL, arrays y nulabilidad a tipos C#.
- Salida por `PluginActionResult.ClipboardText`, sin dependencia de WPF.

## Compilar e instalar

```powershell
dotnet build DBPilot.TableClassExporter.Plugin.csproj -c Debug
```

La DLL resultante es `bin\Debug\net9.0\DBPilot.TableClassExporter.Plugin.dll`. Instálela desde **Configuración → Plugins y complementos → Instalar...**.

## Acción visual declarada

```csharp
registry.RegisterVisualAction(new PluginVisualActionDescriptor(
    id: "dbpilot.table-class-exporter.copy-csharp",
    title: "Generar clase C#",
    location: PluginLocation.TableDataToolbar | PluginLocation.ResultsToolbar,
    icon: "LanguageCsharp",
    order: 200,
    execute: context => Task.FromResult(/* PluginActionResult */),
    toolTip: "Generar una clase C# nullable y copiarla al portapapeles"));
```

Consulte la [guía completa](../../docs/PLUGINS.md) para crear y publicar otros complementos.
