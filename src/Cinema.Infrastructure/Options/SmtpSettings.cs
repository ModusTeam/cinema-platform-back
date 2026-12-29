namespace Cinema.Infrastructure.Options;

public class SmtpSettings
{
    public const string SectionName = "SmtpSettings";
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public Uri? SessionsUrl { get; set; }
    public string SenderEmail { get; set; } = string.Empty;
}