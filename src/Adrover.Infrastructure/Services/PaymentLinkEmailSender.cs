using Microsoft.Extensions.Configuration;
using MimeKit;

namespace Adrover.Infrastructure.Services;

public sealed class PaymentLinkEmailSender(IConfiguration configuration)
{
    public async Task SendAsync(string recipient, string campaignName, string url)
    {
        var host = configuration["Smtp:Host"];
        var username = configuration["Smtp:Username"];
        var password = configuration["Smtp:Password"];
        var from = configuration["Smtp:FromEmail"];
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(from))
            throw new InvalidOperationException("SMTP settings are required to email payment links.");
        var port = int.Parse(configuration["Smtp:Port"] ?? "587");
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(configuration["Smtp:FromName"] ?? "Adrover", from));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = "Adrover campaign payment";
        message.Body = new TextPart("plain")
        {
            Text = $"Complete payment for your Adrover campaign \"{campaignName}\" using this secure Razorpay link:\n\n{url}\n\nContact Adrover if you have questions."
        };
        using var client = new MailKit.Net.Smtp.SmtpClient();
        await client.ConnectAsync(host, port, MailKit.Security.SecureSocketOptions.StartTls);
        await client.AuthenticateAsync(username, password);
        await client.SendAsync(message);
        await client.DisconnectAsync(true);
    }
}
