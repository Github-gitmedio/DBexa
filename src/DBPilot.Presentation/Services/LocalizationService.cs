using System.Globalization;

namespace DBPilot.Presentation.Services;

public sealed record UiLanguageOption(string Code, string DisplayName);

public interface ILocalizationService
{
    string CurrentLanguage { get; }
    IReadOnlyList<UiLanguageOption> Languages { get; }
    event EventHandler? LanguageChanged;
    void SetLanguage(string? language);
    string Translate(string? text);
}

/// <summary>
/// Localización ligera para la interfaz WPF. El catálogo acepta textos de origen tanto en
/// español como en inglés, algo necesario mientras se migra una interfaz histórica bilingüe.
/// Los identificadores SQL, datos del usuario y mensajes del servidor no se modifican.
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    private static readonly IReadOnlyDictionary<string, string> SpanishToEnglish =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Aceptar"] = "OK",
            ["Aplicar"] = "Apply",
            ["Abrir"] = "Open",
            ["Abrir..."] = "Open...",
            ["Abrir script"] = "Open script",
            ["Abrir definición"] = "Open definition",
            ["Abrir datos..."] = "Open data...",
            ["Abrir carpeta"] = "Open folder",
            ["Abrir DDL"] = "Open DDL",
            ["Abrir en editor"] = "Open in editor",
            ["Acciones"] = "Actions",
            ["Actualizar"] = "Refresh",
            ["Actualizar lista"] = "Refresh list",
            ["Actualizar explorador"] = "Refresh Explorer",
            ["Actualizar metadatos"] = "Refresh metadata",
            ["Actualizar sesiones"] = "Refresh sessions",
            ["Agregar a favoritos"] = "Add to favorites",
            ["Agregar columna"] = "Add Column",
            ["Agregar una nueva columna"] = "Add a new column",
            ["Advertencia"] = "Warning",
            ["Anterior"] = "Previous",
            ["Apariencia"] = "Appearance",
            ["Ayuda"] = "Help",
            ["Acerca de DBexa"] = "About DBexa",
            ["Administrador integral para PostgreSQL"] = "Comprehensive PostgreSQL administration",
            ["Archivo"] = "File",
            ["Archivos recientes"] = "Recent files",
            ["Asistente de IA"] = "AI Assistant",
            ["Autor"] = "Author",
            ["Barra de herramientas"] = "Toolbar",
            ["Base de datos"] = "Database",
            ["Base de datos activa"] = "Active database",
            ["Bases de datos"] = "Databases",
            ["Bloqueos"] = "Locks",
            ["Buscar"] = "Find",
            ["Buscar (Ctrl+F)"] = "Find (Ctrl+F)",
            ["Calcular"] = "Calculate",
            ["Cancelar"] = "Cancel",
            ["Cancelar consulta"] = "Cancel query",
            ["Canal de marcadores"] = "Bookmark gutter",
            ["Cerrar"] = "Close",
            ["Cerrar análisis"] = "Close analysis",
            ["Cerrar búsqueda (Esc)"] = "Close search (Esc)",
            ["Columna"] = "Column",
            ["Columnas"] = "Columns",
            ["Comentario"] = "Comment",
            ["Comandos visibles"] = "Visible commands",
            ["Complemento"] = "Plugin",
            ["Conectar"] = "Connect",
            ["Conexión"] = "Connection",
            ["Conexión PostgreSQL activa"] = "Active PostgreSQL connection",
            ["Conexiones"] = "Connections",
            ["Conexiones y scripts"] = "Connections and scripts",
            ["Configuración"] = "Settings",
            ["Configuración global"] = "Global settings",
            ["Configuración para BEGIN"] = "BEGIN settings",
            ["Copiar"] = "Copy",
            ["Copiar nombre"] = "Copy name",
            ["Copiar nombre completo"] = "Copy full name",
            ["Copiar con encabezados"] = "Copy with headers",
            ["Copiar al portapapeles"] = "Copy to clipboard",
            ["Copiar lista de nombres de columnas al portapapeles"] = "Copy List of Column Names to Clipboard",
            ["Datos"] = "Data",
            ["Dependencias"] = "Dependencies",
            ["Desconectar"] = "Disconnect",
            ["Desinstalar"] = "Uninstall",
            ["Detalles"] = "Details",
            ["Detener"] = "Stop",
            ["Duplicar conexión"] = "Duplicate connection",
            ["Duplicar columna"] = "Duplicate Column",
            ["Editar"] = "Edit",
            ["Editar conexión"] = "Edit connection",
            ["Editor de texto"] = "Text editor",
            ["Ejecución"] = "Execution",
            ["Ejecución y análisis"] = "Execution and analysis",
            ["Ejecutar"] = "Execute",
            ["Ejecutar selección (F5)"] = "Execute selection (F5)",
            ["Eliminar"] = "Delete",
            ["Eliminar conexión"] = "Delete connection",
            ["Eliminar tabla"] = "Delete table",
            ["Enviar selección al Asistente de IA"] = "Send selection to AI Assistant",
            ["Error"] = "Error",
            ["Error inesperado"] = "Unexpected error",
            ["Esquema"] = "Schema",
            ["Esquemas"] = "Schemas",
            ["Estado"] = "Status",
            ["Estado actual"] = "Current status",
            ["Estado del servidor"] = "Server status",
            ["Estadísticas"] = "Statistics",
            ["Estimar plan"] = "Estimate plan",
            ["Estructura SQL"] = "SQL Structure",
            ["Exportar"] = "Export",
            ["Exportar lista..."] = "Export List...",
            ["Familia de fuente"] = "Font family",
            ["Fin de línea"] = "End of line",
            ["Flujo"] = "Flow",
            ["Formatear SQL (Ctrl+Shift+F)"] = "Format SQL (Ctrl+Shift+F)",
            ["Funciones"] = "Functions",
            ["Guardar"] = "Save",
            ["Guardar como..."] = "Save as...",
            ["Guardar script"] = "Save script",
            ["Herramientas"] = "Tools",
            ["Historial"] = "History",
            ["Historial SQL"] = "SQL History",
            ["Servidor"] = "Host",
            ["Puerto"] = "Port",
            ["Idioma"] = "Language",
            ["Idioma de la interfaz"] = "Interface language",
            ["Importar datos"] = "Import data",
            ["Información"] = "Information",
            ["Ingeniería PostgreSQL"] = "PostgreSQL Engineering",
            ["Instalar..."] = "Install...",
            ["Interlineado"] = "Line spacing",
            ["Ir a línea (Ctrl+G)"] = "Go to line (Ctrl+G)",
            ["JSON avanzado"] = "Advanced JSON",
            ["Margen derecho"] = "Right padding",
            ["Margen inferior"] = "Bottom padding",
            ["Margen superior"] = "Top padding",
            ["Mensajes"] = "Messages",
            ["Máximo de filas"] = "Maximum rows",
            ["Modelo"] = "Model",
            ["Mostrar diagrama"] = "Show diagram",
            ["Mostrar panel de Resultados"] = "Show Results panel",
            ["Nueva"] = "New",
            ["Nueva conexión"] = "New Connection",
            ["Nueva consulta"] = "New Query",
            ["Nueva tabla"] = "New table",
            ["Nuevo"] = "New",
            ["Números de línea"] = "Line numbers",
            ["Operación"] = "Operation",
            ["Paginación"] = "Pagination",
            ["Paginación global"] = "Global pagination",
            ["Permisos"] = "Permissions",
            ["Clave primaria"] = "Primary Key",
            ["Clave foránea"] = "Foreign Key",
            ["Plan de ejecución"] = "Execution Plan",
            ["Plugins y complementos"] = "Plugins and add-ons",
            ["Ext. de Plugins"] = "Plugin Ext.",
            ["Extensión de Plugins y complementos"] = "Plugin Extensions and Add-ons",
            ["Privacidad y contexto"] = "Privacy and context",
            ["Procedimientos"] = "Procedures",
            ["Propiedades"] = "Properties",
            ["Propiedades..."] = "Properties...",
            ["Proveedor"] = "Provider",
            ["Probar"] = "Test",
            ["Probar conexión"] = "Test connection",
            ["Refrescar"] = "Refresh",
            ["Renombrar"] = "Rename",
            ["Rendimiento"] = "Performance",
            ["Respaldar (Backup)"] = "Backup",
            ["Restaurar"] = "Restore",
            ["Restricciones"] = "Constraints",
            ["Restablecer barra"] = "Reset toolbar",
            ["Resultados"] = "Results",
            ["Sangría"] = "Indentation",
            ["Seleccionar"] = "Select",
            ["Siguiente"] = "Next",
            ["Sí"] = "Yes",
            ["No"] = "No",
            ["Sin conexión"] = "No connection",
            ["Tabla"] = "Table",
            ["Tablas"] = "Tables",
            ["Tamaño"] = "Size",
            ["Tamaño de tabulación"] = "Tab size",
            ["Tema de la aplicación"] = "Application theme",
            ["Terminar sesión"] = "Terminate session",
            ["Tipografía"] = "Typography",
            ["Tipo de dato"] = "Data Type",
            ["Valor predeterminado"] = "Default Value",
            ["Transacciones"] = "Transactions",
            ["Transacción activa"] = "Active transaction",
            ["Transacción de solo lectura"] = "Read-only transaction",
            ["Triggers"] = "Triggers",
            ["Usuarios y roles"] = "Users and roles",
            ["Usuario"] = "Username",
            ["Validar"] = "Validate",
            ["Validar SQL"] = "Validate SQL",
            ["Versión"] = "Version",
            ["Licencia"] = "License",
            ["MIT License"] = "MIT License",
            ["Este programa se distribuye bajo los términos de la licencia MIT."] = "This program is distributed under the terms of the MIT License.",
            ["Bibliotecas"] = "Libraries",
            ["Bibliotecas de terceros"] = "Third-party libraries",
            ["DBexa agradece a los autores y comunidades de los siguientes proyectos. Cada componente conserva su propia licencia."] = "DBexa thanks the authors and communities of the following projects. Each component retains its own license.",
            ["Biblioteca"] = "Library",
            ["Autores / equipo"] = "Authors / team",
            ["Todos los derechos reservados."] = "All rights reserved.",
            ["Vistas"] = "Views",
            ["Visualización"] = "Display",
            ["Usar tema oscuro"] = "Use dark theme",
            ["Guardar contraseña"] = "Save password",
            ["Español"] = "Spanish",
            ["Inglés"] = "English",
            ["Nombre de conexión"] = "Connection name",
            ["Contraseña"] = "Password",
            ["Formato"] = "Format",

            ["Comportamiento de consultas"] = "Query behavior",
            ["Ejecutar solo el texto seleccionado cuando exista"] = "Execute selected text when available",
            ["Iniciar automáticamente una transacción al ejecutar"] = "Automatically start a transaction on execution",
            ["Confirmar automáticamente si la consulta finaliza correctamente"] = "Automatically commit when the query succeeds",
            ["Revertir automáticamente si ocurre un error"] = "Automatically roll back when an error occurs",
            ["Incluir estadísticas de buffers"] = "Include buffer statistics",
            ["Incluir información detallada (VERBOSE)"] = "Include detailed information (VERBOSE)",
            ["Resultados: registros por página"] = "Results: rows per page",
            ["Data: registros por página"] = "Data: rows per page",
            ["Nivel de aislamiento"] = "Isolation level",
            ["Límite de tiempo (segundos)"] = "Timeout (seconds)",
            ["No hay una transacción activa"] = "There is no active transaction",
            ["Esta preferencia se aplica globalmente a ventanas, paneles, grillas y editores."] = "This preference applies globally to windows, panels, grids, and editors.",
            ["Desactive esta opción para utilizar el tema claro."] = "Disable this option to use the light theme.",
            ["El cambio se aplicará al pulsar Aplicar. Cancelar conserva el tema actual."] = "The change is applied when you select Apply. Cancel keeps the current theme.",
            ["Seleccione el idioma utilizado en menús, botones, etiquetas, mensajes y ventanas."] = "Select the language used in menus, buttons, labels, messages, and windows.",
            ["El idioma se aplicará al pulsar Aplicar y se conservará para próximos inicios."] = "The language is applied when you select Apply and is saved for future sessions.",
            ["Se aplica a todos los editores SQL y a los visores de scripts, permisos y triggers."] = "Applies to all SQL editors and script, permission, and trigger viewers.",
            ["Configuración general, editor, IA y complementos"] = "General settings, editor, AI, and plugins",
            ["Configuración general, apariencia, ejecución y transacciones"] = "General settings, appearance, execution, and transactions",
            ["Abrir historial y favoritos SQL"] = "Open SQL history and favorites",
            ["Administrar usuarios y roles PostgreSQL"] = "Manage PostgreSQL users and roles",
            ["Ver sesiones, bloqueos y estadísticas del servidor"] = "View server sessions, locks, and statistics",
            ["Mostrar / ocultar explorador"] = "Show / hide Explorer",
            ["Menú principal"] = "Main menu",
            ["Minimizar"] = "Minimize",
            ["Maximizar o restaurar"] = "Maximize or restore",
            ["Buscar objetos"] = "Search objects",
            ["Search objects"] = "Search objects",
            ["Object Explorer"] = "Object Explorer",
            ["Results"] = "Results",
            ["Messages"] = "Messages",
            ["Execution Plan"] = "Execution Plan",
            ["Statistics"] = "Statistics",
            ["New Connection"] = "New Connection",
            ["New Query"] = "New Query",
            ["Refresh Explorer"] = "Refresh Explorer",
            ["Save password"] = "Save password",
            ["Connection name"] = "Connection name",
            ["Database"] = "Database",
            ["Password"] = "Password",
            ["Username"] = "Username",
            ["Port"] = "Port",
            ["Host"] = "Host",
            ["Provider"] = "Provider",
            ["Save"] = "Save",
            ["Test"] = "Test",
            ["Cancel"] = "Cancel",
            ["Find"] = "Find",
            ["Format"] = "Format"
        };

    private static readonly IReadOnlyDictionary<string, string> EnglishToSpanish =
        SpanishToEnglish
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);

    private string _currentLanguage = "es";

    public static LocalizationService? Active { get; private set; }

    public string CurrentLanguage => _currentLanguage;

    public IReadOnlyList<UiLanguageOption> Languages { get; } =
    [
        new("es", "Español / Spanish"),
        new("en", "Inglés / English")
    ];

    public event EventHandler? LanguageChanged;

    public void SetLanguage(string? language)
    {
        var normalized = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "es";
        Active = this;
        if (string.Equals(_currentLanguage, normalized, StringComparison.Ordinal))
        {
            ApplyCulture(normalized);
            return;
        }

        _currentLanguage = normalized;
        ApplyCulture(normalized);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public string Translate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        if (_currentLanguage == "en")
            return SpanishToEnglish.TryGetValue(text, out var english) ? english : text;
        return EnglishToSpanish.TryGetValue(text, out var spanish) ? spanish : text;
    }

    public static string TranslateCurrent(string? text) => Active?.Translate(text) ?? text ?? string.Empty;

    private static void ApplyCulture(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language == "en" ? "en-US" : "es-BO");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
