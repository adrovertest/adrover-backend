using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Adrover.Api.Configuration;
using Adrover.Api.Controllers;
using Adrover.Api.Middleware;
using Adrover.Api.Services;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Adrover.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

internal static class EmailOtpRegressionChecks
{
    public static async Task RunAsync()
    {
        var name = "Adrover_EmailOtpTests_" + Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = $"Server=(localdb)\\MSSQLLocalDB;Database={name};Integrated Security=true;TrustServerCertificate=true",
            ["Jwt:SecretKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["EmailOtp:HmacKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        });
        builder.Services.AddApplicationServices(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);
        var sender = new FakeSender();
        var clock = new TestClock();
        var existingDraftId = Guid.NewGuid();
        builder.Services.Replace(ServiceDescriptor.Singleton<IRegistrationOtpSender>(sender));
        builder.Services.Replace(ServiceDescriptor.Singleton<IPasswordResetSender>(sender));
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        await using var app = builder.Build();
        app.UseExceptionHandling();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.Urls.Add("http://127.0.0.1:0");
        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("DROP TABLE [EmailOtpSends], [EmailOtps]");
                var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "email-otp.sql"));
                await db.Database.ExecuteSqlRawAsync(migration);
                await db.Database.ExecuteSqlRawAsync(migration);
                var oldUser = new User { Id = Guid.NewGuid(), Email = "old@example.test", Phone = "919000000099", FullName = "Old User", PasswordHash = new PasswordService().HashPassword("StrongPass1!"), Role = UserRole.Client, IsActive = true, CreatedAt = DateTime.UtcNow };
                oldUser.Advertisements.Add(new Adrover.Application.DTOs.Advertisement.RegistrationDraftRequest { Id = existingDraftId, Name = "Existing", Brand = "Brand", TargetArea = "Area", VideoDurationSeconds = 10 }.CreateAdvertisement(oldUser.Id));
                db.Users.Add(oldUser);
                db.Users.Add(new User { Id = Guid.NewGuid(), Email = "inactive@example.test", Phone = "919000000095", FullName = "Inactive", PasswordHash = "hash", Role = UserRole.Client, IsActive = false, CreatedAt = DateTime.UtcNow });
                db.Users.Add(new User { Id = Guid.NewGuid(), Email = "driver@example.test", Phone = "919000000096", FullName = "Driver", PasswordHash = "hash", Role = UserRole.Driver, IsActive = true, CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            try
            {
                await new SmtpRegistrationOtpSender(new ConfigurationBuilder().Build()).SendAsync("test@example.test", "123456", CancellationToken.None);
                throw new Exception("Missing SMTP configuration must fail explicitly.");
            }
            catch (SmtpConfigurationException ex) when (ex.Message == "SMTP configuration is incomplete.") { }
            async Task Expect(HttpResponseMessage response, HttpStatusCode expected)
            {
                if (response.StatusCode != expected) throw new Exception($"Expected {expected}, got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
            Task<HttpResponseMessage> Send(string email) => client.PostAsJsonAsync("/api/v1/auth/email-otp/send", new { email });
            Task<HttpResponseMessage> Verify(string email, string? code) => client.PostAsJsonAsync("/api/v1/auth/email-otp/verify", new { email, code });
            Task<HttpResponseMessage> CheckPhone(string email, string? code, string phone) => client.PostAsJsonAsync("/api/v1/auth/registration/check-phone", new { email, code, phone });
            Task<HttpResponseMessage> CheckContact(object contact) => client.PostAsJsonAsync("/api/v1/auth/registration/check-contact", contact);
            Task<HttpResponseMessage> Register(string email, string phone, string? code) => client.PostAsJsonAsync("/api/v1/auth/register", new { email, phone, fullName = "Test Client", password = "StrongPass1!", role = "Client", emailOtp = code });

            await Expect(await CheckContact(new { email = " OLD@example.test " }), HttpStatusCode.Conflict);
            await Expect(await CheckContact(new { email = "fresh@example.test" }), HttpStatusCode.OK);
            await Expect(await CheckContact(new { email = "not-an-email" }), HttpStatusCode.BadRequest);
            await Expect(await CheckContact(new { phone = "919000000099" }), HttpStatusCode.Conflict);
            await Expect(await CheckContact(new { phone = "919000000001" }), HttpStatusCode.OK);
            await Expect(await CheckContact(new { phone = "123" }), HttpStatusCode.BadRequest);
            await Expect(await CheckContact(new { email = "fresh@example.test", phone = "919000000001" }), HttpStatusCode.BadRequest);
            await Expect(await CheckContact(new { }), HttpStatusCode.BadRequest);
            await Expect(await client.PostAsJsonAsync("/api/v1/auth/client-login", new { email = "old@example.test", password = "StrongPass1!" }), HttpStatusCode.OK);
            await Expect(await Send("not-an-email"), HttpStatusCode.BadRequest);
            await Expect(await Register("none@example.test", "919000000001", null), HttpStatusCode.BadRequest);
            var hmacKey = builder.Configuration["EmailOtp:HmacKey"];
            builder.Configuration["EmailOtp:HmacKey"] = "invalid";
            await Expect(await Send("no-key@example.test"), HttpStatusCode.ServiceUnavailable);
            await Expect(await Register("no-key@example.test", "919000000001", "123456"), HttpStatusCode.ServiceUnavailable);
            builder.Configuration["EmailOtp:HmacKey"] = hmacKey;
            await Expect(await Send("  USER@example.test "), HttpStatusCode.OK);
            var code = sender.Codes["user@example.test"];
            await Expect(await Verify("other@example.test", code), HttpStatusCode.BadRequest);
            await Expect(await Verify("user@example.test", "999999" == code ? "000000" : "999999"), HttpStatusCode.BadRequest);
            await Expect(await Verify(" USER@example.test ", code), HttpStatusCode.OK);
            await Expect(await CheckPhone("user@example.test", code, "919000000099"), HttpStatusCode.Conflict);
            await Expect(await CheckPhone("user@example.test", code, "919000000001"), HttpStatusCode.OK);
            await Expect(await CheckPhone("other@example.test", code, "919000000099"), HttpStatusCode.BadRequest);
            await Expect(await Register("other@example.test", "919000000001", code), HttpStatusCode.BadRequest);
            await Expect(await Register("user@example.test", "919000000001", "999999" == code ? "000000" : "999999"), HttpStatusCode.BadRequest);
            await Expect(await Register("USER@example.test", "919000000001", code), HttpStatusCode.OK);
            await Expect(await Verify("user@example.test", code), HttpStatusCode.BadRequest);
            await Expect(await Register("user@example.test", "919000000002", code), HttpStatusCode.BadRequest);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                var user = await db.Users.SingleAsync(x => x.Email == "user@example.test");
                if (!user.IsEmailVerified || await db.EmailOtps.CountAsync() != 0) throw new Exception("Verification and consumption must persist atomically.");
            }
            var emailConflict = await Send("old@example.test");
            await Expect(emailConflict, HttpStatusCode.Conflict);
            if (!(await emailConflict.Content.ReadAsStringAsync()).Contains("email is already registered")) throw new Exception("Email conflict must be actionable.");
            if (sender.Codes.ContainsKey("old@example.test")) throw new Exception("A registered email must not receive a code.");
            await Expect(await Send("new-conflict@example.test"), HttpStatusCode.OK);
            var conflictCode = sender.Codes["new-conflict@example.test"];
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                db.Users.Add(new User { Id = Guid.NewGuid(), Email = "new-conflict@example.test", Phone = "919000000097", FullName = "Existing User", PasswordHash = "hash", Role = UserRole.Client, IsActive = true, CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            var lateConflict = await Register("new-conflict@example.test", "919000000098", conflictCode);
            await Expect(lateConflict, HttpStatusCode.Conflict);
            if (!(await lateConflict.Content.ReadAsStringAsync()).Contains("\"email\"")) throw new Exception("Registration must identify a late email conflict.");
            await Expect(await Send("expire@example.test"), HttpStatusCode.OK);
            var expiredCode = sender.Codes["expire@example.test"];
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                await db.EmailOtps.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
            }
            await Expect(await Verify("expire@example.test", expiredCode), HttpStatusCode.BadRequest);
            await Expect(await CheckPhone("expire@example.test", expiredCode, "919000000099"), HttpStatusCode.BadRequest);
            await Expect(await Register("expire@example.test", "919000000003", expiredCode), HttpStatusCode.BadRequest);
            await Expect(await Send("attempt@example.test"), HttpStatusCode.OK);
            var attemptedCode = sender.Codes["attempt@example.test"];
            for (var i = 0; i < 5; i++) await Expect(await Verify("attempt@example.test", attemptedCode == "999999" ? "000000" : "999999"), HttpStatusCode.BadRequest);
            await Expect(await Verify("attempt@example.test", attemptedCode), HttpStatusCode.BadRequest);
            await Expect(await Register("attempt@example.test", "919000000004", attemptedCode), HttpStatusCode.BadRequest);
            await Expect(await Send("rate@example.test"), HttpStatusCode.OK);
            var replacedCode = sender.Codes["rate@example.test"];
            await Expect(await Send("rate@example.test"), HttpStatusCode.OK);
            var currentCode = sender.Codes["rate@example.test"];
            if (replacedCode == currentCode) throw new Exception("A resend must replace the code.");
            await Expect(await Verify("rate@example.test", replacedCode), HttpStatusCode.BadRequest);
            await Expect(await Register("rate@example.test", "919000000008", replacedCode), HttpStatusCode.BadRequest);
            var phoneConflict = await Register("rate@example.test", "919000000099", currentCode);
            await Expect(phoneConflict, HttpStatusCode.Conflict);
            if (!(await phoneConflict.Content.ReadAsStringAsync()).Contains("mobile number is already registered")) throw new Exception("Phone conflict must be actionable.");
            await Expect(await Register("rate@example.test", "919000000008", currentCode), HttpStatusCode.OK);
            for (var i = 0; i < 4; i++) await Expect(await Send("repeat@example.test"), HttpStatusCode.OK);
            sender.Fail = true;
            await Expect(await Send("failure@example.test"), HttpStatusCode.ServiceUnavailable);
            sender.Fail = false;
            await Expect(await Register("failure@example.test", "919000000005", sender.Codes["failure@example.test"]), HttpStatusCode.BadRequest);
            await Expect(await Send("rollback@example.test"), HttpStatusCode.OK);
            var rollbackCode = sender.Codes["rollback@example.test"];
            Task<HttpResponseMessage> RegisterDraft(Guid draftId) => client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                email = "rollback@example.test", phone = "919000000011", fullName = "Test Client", password = "StrongPass1!", role = "Client", emailOtp = rollbackCode,
                advertisement = new { id = draftId, name = "New draft", brand = "Brand", targetArea = "Area", videoDurationSeconds = 10 }
            });
            await Expect(await RegisterDraft(existingDraftId), HttpStatusCode.Conflict);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                if (await db.Users.AnyAsync(x => x.Email == "rollback@example.test")) throw new Exception("A failed draft insert must roll back the user.");
            }
            var newDraftId = Guid.NewGuid();
            await Expect(await RegisterDraft(newDraftId), HttpStatusCode.OK);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                if (!await db.Advertisements.AnyAsync(x => x.Id == newDraftId && x.Client != null && x.Client.Email == "rollback@example.test")) throw new Exception("Successful registration must persist its draft.");
            }
            await Expect(await Send("race@example.test"), HttpStatusCode.OK);
            var raceCode = sender.Codes["race@example.test"];
            var race = await Task.WhenAll(Register("race@example.test", "919000000006", raceCode), Register("race@example.test", "919000000007", raceCode));
            if (race.Count(x => x.StatusCode == HttpStatusCode.OK) != 1) throw new Exception("Concurrent registrations must have exactly one winner.");
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                if (await db.Users.CountAsync(x => x.Email == "race@example.test") != 1) throw new Exception("Race created duplicate accounts.");
            }
            sender.BlockEmail = "send-race@example.test";
            var pendingSend = Send(sender.BlockEmail);
            await sender.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var firstCode = sender.Codes[sender.BlockEmail];
            var nextSend = Send(sender.BlockEmail);
            sender.Release.TrySetResult();
            await Expect(await pendingSend, HttpStatusCode.OK);
            await Expect(await nextSend, HttpStatusCode.OK);
            await Expect(await Verify(sender.BlockEmail, firstCode), HttpStatusCode.BadRequest);
            await Expect(await Register(sender.BlockEmail, "919000000012", sender.Codes[sender.BlockEmail]), HttpStatusCode.OK);
            for (var i = 0; i < 22; i++) await Expect(await Send($"ip-{i}@example.test"), HttpStatusCode.OK);
            Task<HttpResponseMessage> ResetCheck(string email) => client.PostAsJsonAsync("/api/v1/auth/password-reset/check-email", new { email });
            Task<HttpResponseMessage> ResetSend(string email) => client.PostAsJsonAsync("/api/v1/auth/password-reset/send", new { email });
            Task<HttpResponseMessage> Reset(string email, string code, string newPassword) => client.PostAsJsonAsync("/api/v1/auth/password-reset/complete", new { email, code, newPassword });
            await Expect(await ResetCheck(" OLD@example.test "), HttpStatusCode.OK);
            await Expect(await ResetCheck("missing@example.test"), HttpStatusCode.NotFound);
            await Expect(await ResetCheck("inactive@example.test"), HttpStatusCode.NotFound);
            await Expect(await ResetCheck("driver@example.test"), HttpStatusCode.NotFound);
            await Expect(await ResetCheck("not-an-email"), HttpStatusCode.BadRequest);
            if (sender.ResetCodes.Count != 0) throw new Exception("Checking an email must not send a code.");
            await Expect(await ResetSend("missing@example.test"), HttpStatusCode.OK);
            if (sender.ResetCodes.ContainsKey("missing@example.test")) throw new Exception("Unknown users must not receive reset codes.");
            await Expect(await ResetSend(" OLD@example.test "), HttpStatusCode.OK);
            var resetCode = sender.ResetCodes["old@example.test"];
            await Expect(await Reset("old@example.test", resetCode, "weak"), HttpStatusCode.BadRequest);
            await Expect(await Reset("old@example.test", resetCode == "999999" ? "000000" : "999999", "NewStrong1!"), HttpStatusCode.BadRequest);
            await Expect(await Reset("old@example.test", resetCode, "NewStrong1!"), HttpStatusCode.OK);
            await Expect(await Reset("old@example.test", resetCode, "NewStrong1!"), HttpStatusCode.BadRequest);
            await using (var resetScope = app.Services.CreateAsyncScope())
            {
                var db = resetScope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                var user = await db.Users.SingleAsync(x => x.Email == "old@example.test");
                if (!new PasswordService().VerifyPassword("NewStrong1!", user.PasswordHash)) throw new Exception("Reset must update the password.");
                if (await db.RefreshTokens.AnyAsync(x => x.UserId == user.Id && x.RevokedAt == null)) throw new Exception("Reset must revoke refresh tokens.");
            }
            await Expect(await client.PostAsJsonAsync("/api/v1/auth/client-login", new { email = "old@example.test", password = "NewStrong1!" }), HttpStatusCode.OK);
            await Expect(await ResetSend("old@example.test"), HttpStatusCode.OK);
            var expiredReset = sender.ResetCodes["old@example.test"];
            clock.Advance(TimeSpan.FromMinutes(11));
            await Expect(await Reset("old@example.test", expiredReset, "NewStrong1!"), HttpStatusCode.BadRequest);
            await Expect(await ResetSend("old@example.test"), HttpStatusCode.OK);
            var attemptedReset = sender.ResetCodes["old@example.test"];
            for (var i = 0; i < 5; i++) await Expect(await Reset("old@example.test", attemptedReset == "999999" ? "000000" : "999999", "NewStrong1!"), HttpStatusCode.BadRequest);
            await Expect(await Reset("old@example.test", attemptedReset, "NewStrong1!"), HttpStatusCode.BadRequest);
            await Expect(await ResetSend("old@example.test"), HttpStatusCode.TooManyRequests);
            await Expect(await ResetSend("race@example.test"), HttpStatusCode.OK);
            var previousReset = sender.ResetCodes["race@example.test"];
            await Expect(await ResetSend("race@example.test"), HttpStatusCode.OK);
            var currentReset = sender.ResetCodes["race@example.test"];
            if (previousReset == currentReset) throw new Exception("A reset resend must replace the code.");
            await Expect(await Reset("race@example.test", previousReset, "NewStrong1!"), HttpStatusCode.BadRequest);
            var resetRace = await Task.WhenAll(Reset("race@example.test", currentReset, "NewStrong1!"), Reset("race@example.test", currentReset, "NewStrong1!"));
            if (resetRace.Count(x => x.StatusCode == HttpStatusCode.OK) != 1 || resetRace.Count(x => x.StatusCode == HttpStatusCode.BadRequest) != 1)
                throw new Exception("A reset code must have exactly one concurrent winner.");
            sender.FailReset = true;
            await Expect(await ResetSend("rollback@example.test"), HttpStatusCode.ServiceUnavailable);
            var failedReset = sender.ResetCodes["rollback@example.test"];
            sender.FailReset = false;
            await Expect(await Reset("rollback@example.test", failedReset, "NewStrong1!"), HttpStatusCode.BadRequest);
            await Expect(await ResetSend("rollback@example.test"), HttpStatusCode.OK);
            await Expect(await Reset("rollback@example.test", sender.ResetCodes["rollback@example.test"], "NewStrong1!"), HttpStatusCode.OK);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AdRoverDbContext>();
                await db.Database.ExecuteSqlRawAsync("DELETE FROM [EmailOtpSends]; DROP TABLE [EmailOtps]");
            }
            await Expect(await Send("outage@example.test"), HttpStatusCode.ServiceUnavailable);
            await Expect(await Verify("outage@example.test", "123456"), HttpStatusCode.ServiceUnavailable);
            await Expect(await Register("outage@example.test", "919000000010", "123456"), HttpStatusCode.ServiceUnavailable);
            Console.WriteLine("Email OTP integration checks passed.");
        }
        finally
        {
            await app.StopAsync();
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AdRoverDbContext>().Database.EnsureDeletedAsync();
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now = now.Add(duration);
    }

    private sealed class FakeSender : IRegistrationOtpSender, IPasswordResetSender
    {
        public ConcurrentDictionary<string, string> Codes { get; } = new();
        public ConcurrentDictionary<string, string> ResetCodes { get; } = new();
        public bool FailReset { get; set; }
        public Task SendResetAsync(string email, string code, CancellationToken cancellationToken)
        {
            ResetCodes[email] = code;
            if (FailReset) throw new SmtpConfigurationException("Simulated delivery failure");
            return Task.CompletedTask;
        }
        public bool Fail { get; set; }
        public string? BlockEmail { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task SendAsync(string email, string code, CancellationToken cancellationToken)
        {
            Codes[email] = code;
            if (Fail) throw new SmtpConfigurationException("Simulated delivery failure");
            if (email == BlockEmail)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
        }
    }
}
