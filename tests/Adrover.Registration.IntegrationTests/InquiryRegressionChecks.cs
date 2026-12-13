using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Adrover.Api.Configuration;
using Adrover.Api.Controllers;
using Adrover.Application.DTOs;
using Adrover.Backend.Controllers;
using Adrover.Backend.Services;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

internal static class InquiryRegressionChecks
{
    public static async Task RunAsync()
    {
        var inquiry = new Dictionary<string, string>
        {
            ["name"] = "Test Client", ["business"] = "Test Business",
            ["email"] = "client@example.com", ["phone"] = "",
            ["goal"] = "Discuss a campaign idea", ["format"] = "Cabs", ["message"] = ""
        };
        var settings = new Dictionary<string, string?>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var service = new InquiryService(new UnusedHttpClientFactory(), configuration,
            new TestEnvironment(), NullLogger<InquiryService>.Instance);

        var missingAdmin = await service.SendAsync(inquiry, "test", CancellationToken.None);
        Check(missingAdmin.Count == 1 && !missingAdmin[0].Accepted && !missingAdmin[0].Simulated
            && missingAdmin[0].Error == "SMTP credentials or admin/sender email are not configured correctly.",
            "An invalid admin address must fail explicitly.");

        configuration["Smtp:AdminEmail"] = "admin@example.com";
        var missingCredentials = await service.SendAsync(inquiry, "test", CancellationToken.None);
        Check(!missingCredentials[0].Accepted && missingCredentials[0].Error != null,
            "Missing SMTP credentials must not report acceptance.");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            configuration["Smtp:Host"] = "127.0.0.1";
            configuration["Smtp:Port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
            configuration["Smtp:Username"] = "test-user";
            configuration["Smtp:Password"] = "test-password";
            configuration["Smtp:FromEmail"] = "sender@example.com";
            var accept = listener.AcceptTcpClientAsync();
            var send = service.SendAsync(inquiry, "test", CancellationToken.None);
            using (await accept.WaitAsync(TimeSpan.FromSeconds(10))) { }
            var interrupted = await send.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!interrupted[0].Accepted && interrupted[0].Error is string error
                && error.Contains("acceptance is unknown", StringComparison.OrdinalIgnoreCase),
                "An interrupted SMTP connection must report an uncertain outcome.");
        }
        finally
        {
            listener.Stop();
        }

        await CheckAdminEmailAsync(service, configuration, inquiry);
        await CheckSavedEnquiriesAsync(inquiry);
        Console.WriteLine("Inquiry regression checks passed: persistence, pagination and SMTP delivery outcomes.");
    }

    private static async Task CheckAdminEmailAsync(InquiryService service, IConfiguration configuration, Dictionary<string, string> inquiry)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            configuration["Smtp:Port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var receive = ReceiveAsync();
            var result = await service.SendAsync(inquiry, "mail-test", timeout.Token);
            var (commands, message) = await receive;
            Check(result.Count == 1 && result[0].Channel == "email" && result[0].Accepted, "An enquiry must send exactly one accepted admin email.");
            Check(commands.Any(x => x.StartsWith("MAIL FROM:<sender@example.com>", StringComparison.OrdinalIgnoreCase)), "SMTP envelope must use the configured sender.");
            Check(commands.Count(x => x.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase)) == 1 && commands.Any(x => x.StartsWith("RCPT TO:<admin@example.com>", StringComparison.OrdinalIgnoreCase)), "Only the configured admin must receive the enquiry.");
            Check(message.Contains("From: Adrover <sender@example.com>", StringComparison.OrdinalIgnoreCase) && message.Contains("Reply-To: client@example.com", StringComparison.OrdinalIgnoreCase), "The sender and customer reply-to must remain distinct.");
            Check(message.Contains("Test Business", StringComparison.Ordinal), "The admin message must contain the enquiry details.");

            async Task<(List<string>, string)> ReceiveAsync()
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                await using var writer = new StreamWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                var commands = new List<string>();
                var message = new System.Text.StringBuilder();
                await writer.WriteLineAsync("220 localhost ready");
                while (await reader.ReadLineAsync(timeout.Token) is { } line)
                {
                    commands.Add(line);
                    if (line.StartsWith("EHLO ", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("250-localhost\r\n250 AUTH PLAIN");
                    else if (line.StartsWith("AUTH PLAIN", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("235 authenticated");
                    else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("250 ok");
                    else if (line == "DATA")
                    {
                        await writer.WriteLineAsync("354 send message");
                        while (await reader.ReadLineAsync(timeout.Token) is { } content && content != ".") message.AppendLine(content);
                        await writer.WriteLineAsync("250 accepted");
                        return (commands, message.ToString());
                    }
                    else throw new InvalidOperationException("Unexpected SMTP command: " + line.Split(' ')[0]);
                }
                throw new InvalidOperationException("SMTP connection closed before message submission.");
            }
        }
        finally { listener.Stop(); }
    }

    private static async Task CheckSavedEnquiriesAsync(Dictionary<string, string> inquiry)
    {
        var name = "Adrover_InquiryTests_" + Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = $"Server=(localdb)\\MSSQLLocalDB;Database={name};Integrated Security=true;TrustServerCertificate=true",
            ["Jwt:SecretKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        });
        builder.Services.AddApplicationServices(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(InquiryController).Assembly);
        await using var app = builder.Build();
        app.MapControllers();
        app.Urls.Add("http://127.0.0.1:0");
        try
        {
            await using (var setupScope = app.Services.CreateAsyncScope())
                await setupScope.ServiceProvider.GetRequiredService<AdRoverDbContext>().Database.EnsureCreatedAsync();
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var saved = await client.PostAsJsonAsync("/api/inquiries", inquiry);
            Check(saved.StatusCode == HttpStatusCode.OK, "A saved enquiry must not be reported as a failed submission when notification fails.");
            using var savedJson = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            Check(savedJson.RootElement.GetProperty("status").GetString() == "saved_notification_failed", "Notification failure must be explicit.");
            builder.Configuration["Notifications:Mode"] = "Simulation";
            using var simulated = await client.PostAsJsonAsync("/api/inquiries", inquiry);
            using var simulatedJson = JsonDocument.Parse(await simulated.Content.ReadAsStringAsync());
            Check(simulated.StatusCode == HttpStatusCode.OK && simulatedJson.RootElement.GetProperty("status").GetString() == "simulated", "Simulation must be clearly identified.");
            var invalid = new Dictionary<string, string>(inquiry) { ["phone"] = "123" };
            using var bad = await client.PostAsJsonAsync("/api/inquiries", invalid);
            Check(bad.StatusCode == HttpStatusCode.BadRequest, "Invalid contact details must be rejected.");
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
            Check(await db.Enquiries.CountAsync() == 2, "Only valid submissions must be persisted.");
            Check(await db.Enquiries.AllAsync(x => x.BusinessName == inquiry["business"] && x.Status == "New"), "Saved enquiries must appear as new for the admin.");
            for (var i = 0; i < 100; i++) db.Enquiries.Add(new Enquiry { Id = Guid.NewGuid(), Name = "Page test", Phone = "", Email = "page@example.test", Message = "", Subject = "Test", Status = "New", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            var admin = ActivatorUtilities.CreateInstance<AdminController>(scope.ServiceProvider);
            var page = await admin.GetEnquiries(null, null, 2, 100);
            var response = (page as OkObjectResult)?.Value as ApiResponse<AdminEnquiryListResponseDto>;
            Check(response?.Data?.PageNumber == 2 && response.Data.PageSize == 100 && response.Data.Total == 102 && response.Data.Items.Count == 2, "Admin enquiries must return correct second-page metadata and records.");
            Check(await admin.GetEnquiries(null, null, 0, 100) is BadRequestObjectResult, "Invalid admin pages must be rejected.");
        }
        finally
        {
            await app.StopAsync();
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AdRoverDbContext>().Database.EnsureDeletedAsync();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class UnusedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("HTTP was not expected.");
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "InquiryRegressionChecks";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
