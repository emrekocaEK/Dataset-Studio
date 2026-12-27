using System.ComponentModel.DataAnnotations;
using Npgsql;

namespace DatasetStudio.Web.ViewModels;

public sealed class DatabaseSetupViewModel
{
    [Required]
    public string Host { get; set; } = "localhost";

    [Range(1, 65535)]
    public int Port { get; set; } = 5432;

    [Required]
    public string Database { get; set; } = "DatasetStudio";

    [Required]
    public string Username { get; set; } = "postgres";

    [DataType(DataType.Password)]
    public string? Password { get; set; }

    public string SslMode { get; set; } = "Prefer";

    public string? CurrentError { get; set; }

    public string? ConfigSource { get; set; }

    public bool IsConnected { get; set; }

    public string BuildConnectionString()
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host.Trim(),
            Port = Port,
            Database = Database.Trim(),
            Username = Username.Trim(),
            Password = Password ?? string.Empty,
            SslMode = Enum.TryParse<Npgsql.SslMode>(SslMode, ignoreCase: true, out var mode)
                ? mode
                : Npgsql.SslMode.Prefer,
            Timeout = 10,
            CommandTimeout = 30
        };

        return builder.ConnectionString;
    }

    public static string[] AvailableSslModes =>
    [
        "Disable",
        "Allow",
        "Prefer",
        "Require",
        "VerifyCA",
        "VerifyFull"
    ];
}
