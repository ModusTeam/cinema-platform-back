using System.Net.Http.Json;
using Cinema.Infrastructure.Options;

namespace Cinema.Infrastructure.Services;

internal static class MailpitDelivery
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    });

    public static async Task SendAsync(SmtpSettings settings, string to, string subject, string body,
        bool html, byte[]? attachment, string? attachmentName, CancellationToken ct)
    {
        var endpoint = new UriBuilder(Uri.UriSchemeHttp, settings.Host, settings.MailpitApiPort, "api/v1/send");
        using var response = await Client.PostAsJsonAsync(endpoint.Uri, new
        {
            From = new { Email = settings.SenderEmail, Name = "Cinema Platform" },
            To = new[] { new { Email = to } },
            Subject = subject,
            Text = html ? string.Empty : body,
            HTML = html ? body : string.Empty,
            Attachments = attachment is not null && !string.IsNullOrEmpty(attachmentName)
                ? new[] { new { FileName = attachmentName, Content = attachment } }
                : []
        }, ct);
        response.EnsureSuccessStatusCode();
    }
}
