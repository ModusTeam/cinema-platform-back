namespace Cinema.Infrastructure.Options;

public class SmtpSettings
{
    public int MailpitApiPort { get; set; } = 8025;

    public bool RequiresTls(string environmentName) =>
        !(environmentName == "Testing" && Port == 1025 &&
          Host is "mailpit" or "127.0.0.1" &&
          string.IsNullOrEmpty(Username) && string.IsNullOrEmpty(Password));

    public const string SectionName = "SmtpSettings";
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public Uri? SessionsUrl { get; set; }
    public string SenderEmail { get; set; } = string.Empty;
}