namespace DBPilot.Domain.Exceptions;

public class DatabaseConnectionException : Exception
{
    public string Host { get; }
    public int Port { get; }

    public DatabaseConnectionException(string host, int port, Exception innerException)
        : base(
            $"No se pudo conectar al servidor \"{host}:{port}\". " +
            "Verifique que el motor de base de datos esté en ejecución y que los datos de conexión " +
            "(host, puerto, usuario y contraseña) sean correctos.",
            innerException)
    {
        Host = host;
        Port = port;
    }
}
