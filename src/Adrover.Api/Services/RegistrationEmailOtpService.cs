using System.Data;
using System.Data.Common;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace Adrover.Api.Services;

public interface IRegistrationOtpSender
{
    Task SendAsync(string email, string code, CancellationToken cancellationToken);
}

public sealed class SmtpConfigurationException(string message) : Exception(message);

public sealed class SmtpRegistrationOtpSender(IConfiguration configuration) : IRegistrationOtpSender, IPasswordResetSender
{
    public Task SendAsync(string email, string code, CancellationToken cancellationToken) =>
        SendMessageAsync(email, "Adrover email verification code", $"Your Adrover verification code is {code}. It expires in 10 minutes. Do not share it.", cancellationToken);

    public Task SendResetAsync(string email, string code, CancellationToken cancellationToken) =>
        SendMessageAsync(email, "Adrover password reset code", $"Your Adrover password reset code is {code}. It expires in 10 minutes. Do not share it. If you did not request this, ignore this email.", cancellationToken);

    private async Task SendMessageAsync(string email, string subject, string body, CancellationToken cancellationToken)
    {
        var host = configuration["Smtp:Host"];
        var username = configuration["Smtp:Username"];
        var password = configuration["Smtp:Password"];
        var from = configuration["Smtp:FromEmail"];
        var portText = configuration["Smtp:Port"] ?? "587";
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(from) ||
            !int.TryParse(portText, out var port) || port < 1 || port > 65535)
            throw new SmtpConfigurationException("SMTP configuration is incomplete.");
        var message = new MimeMessage();
        try
        {
            message.From.Add(new MailboxAddress(configuration["Smtp:FromName"] ?? "Adrover", from));
            var replyTo = configuration["Smtp:ReplyTo"];
            if (!string.IsNullOrWhiteSpace(replyTo)) message.ReplyTo.Add(MailboxAddress.Parse(replyTo));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new SmtpConfigurationException("SMTP sender or reply-to address is invalid.");
        }
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body };
        using var client = new MailKit.Net.Smtp.SmtpClient { Timeout = 15000 };
        await client.ConnectAsync(host, port, port == 465 ? MailKit.Security.SecureSocketOptions.SslOnConnect : MailKit.Security.SecureSocketOptions.StartTls, cancellationToken);
        await client.AuthenticateAsync(username, password, cancellationToken);
        await client.SendAsync(message, cancellationToken);
        // SMTP acceptance is final; disposing the connection does not issue QUIT.
    }
}

public enum EmailOtpResult { Success, Invalid, Unavailable, Conflict, EmailConflict, PhoneConflict }

public sealed class RegistrationEmailOtpService(AdRoverDbContext db, IConfiguration configuration,
    IRegistrationOtpSender sender, TimeProvider timeProvider, ILogger<RegistrationEmailOtpService> logger)
{
    public bool Enabled => !string.Equals(configuration["EmailOtp:Enabled"], "false", StringComparison.OrdinalIgnoreCase);

    public static string? NormalizeEmail(string? email)
    {
        var normalized = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized) || normalized.Length > 255) return null;
        return MailAddress.TryCreate(normalized, out var parsed) && parsed.Address == normalized ? normalized : null;
    }

    private byte[]? Key()
    {
        try
        {
            var bytes = Convert.FromBase64String(configuration["EmailOtp:HmacKey"] ?? "");
            return bytes.Length >= 32 ? bytes : null;
        }
        catch (FormatException) { return null; }
    }

    private static string Digest(byte[] key, string value) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)));

    private Task LockAsync(CancellationToken ct) => db.Database.ExecuteSqlRawAsync(
        "DECLARE @result int; EXEC @result = sp_getapplock @Resource = 'AdroverEmailOtp', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000; IF @result < 0 THROW 51000, 'Email OTP lock unavailable', 1;", ct);

    private async Task AcquireDeliveryLockAsync(string resource, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "DECLARE @result int; EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 20000; SELECT @result;";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.Value = resource;
        command.Parameters.Add(parameter);
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(ct));
        if (result < 0) throw new TimeoutException("Email OTP delivery lock unavailable.");
    }

    private async Task CleanupChallengeAsync(string emailKey, Guid id)
    {
        try
        {
            await db.EmailOtps.Where(x => x.EmailKey == emailKey && x.Id == id).ExecuteDeleteAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or TimeoutException)
        {
            logger.LogWarning("Email OTP delivery cleanup failed: {FailureType}.", ex.GetType().Name);
        }
    }

    public async Task<EmailOtpResult> SendAsync(string email, CancellationToken ct)
    {
        var key = Key();
        if (!Enabled) return EmailOtpResult.Unavailable;
        if (key == null)
        {
            logger.LogWarning("Email OTP HMAC key is missing or invalid.");
            return EmailOtpResult.Unavailable;
        }
        var emailKey = Digest(key, "email:" + email);
        var resource = "AdroverEmailOtpSend:" + emailKey;
        var acquired = false;
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            if (await db.Users.AnyAsync(x => x.Email == email, ct))
                return EmailOtpResult.EmailConflict;
            await AcquireDeliveryLockAsync(resource, ct);
            acquired = true;
            return await SendLockedAsync(email, emailKey, key, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (DbException or TimeoutException))
        {
            logger.LogWarning("Email OTP persistence unavailable: {FailureType}.", ex.GetType().Name);
            return EmailOtpResult.Unavailable;
        }
        finally
        {
            if (acquired && db.Database.GetDbConnection().State == ConnectionState.Open)
            {
                try
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"EXEC sp_releaseapplock @Resource={resource}, @LockOwner='Session'", CancellationToken.None);
                }
                catch (Exception ex) when (ex is DbException or TimeoutException)
                {
                    logger.LogWarning("Email OTP delivery lock release failed: {FailureType}.", ex.GetType().Name);
                }
            }
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<EmailOtpResult> SendLockedAsync(string email, string emailKey, byte[] key, CancellationToken ct)
    {
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var id = Guid.NewGuid();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(ct);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            await db.EmailOtps.Where(x => x.ExpiresAt < now.AddHours(-24)).ExecuteDeleteAsync(ct);
            var challenge = await db.EmailOtps.SingleOrDefaultAsync(x => x.EmailKey == emailKey, ct);
            if (challenge == null)
            {
                challenge = new EmailOtp { EmailKey = emailKey };
                db.EmailOtps.Add(challenge);
            }
            var codeHash = Digest(key, "code:" + emailKey + ":" + code);
            while (challenge.CodeHash == codeHash)
            {
                code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                codeHash = Digest(key, "code:" + emailKey + ":" + code);
            }
            challenge.Id = id;
            challenge.CodeHash = codeHash;
            challenge.ExpiresAt = now.AddMinutes(10);
            challenge.Attempts = 0;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (DbException or DbUpdateException or TimeoutException))
        {
            logger.LogWarning("Email OTP persistence unavailable: {FailureType}.", ex.GetType().Name);
            return EmailOtpResult.Unavailable;
        }

        try
        {
            await sender.SendAsync(email, code, ct);
            return EmailOtpResult.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CleanupChallengeAsync(emailKey, id);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (SmtpConfigurationException or MailKit.Net.Smtp.SmtpCommandException or MailKit.Net.Smtp.SmtpProtocolException or MailKit.Security.AuthenticationException or MailKit.Security.SslHandshakeException or MailKit.ServiceNotConnectedException or MailKit.ServiceNotAuthenticatedException or IOException or SocketException or TimeoutException or OperationCanceledException))
        {
            logger.LogWarning("Email OTP delivery failed: {FailureType}.", ex.GetType().Name);
            await CleanupChallengeAsync(emailKey, id);
            return EmailOtpResult.Unavailable;
        }
    }

    private async Task<bool> IsValidChallengeAsync(string emailKey, string? code, byte[] key, CancellationToken ct)
    {
        var challenge = await db.EmailOtps.SingleOrDefaultAsync(x => x.EmailKey == emailKey, ct);
        if (challenge == null || challenge.ExpiresAt <= timeProvider.GetUtcNow().UtcDateTime || challenge.Attempts >= 5)
            return false;
        var validFormat = code != null && code.Length == 6 && code.All(c => c >= '0' && c <= '9');
        var supplied = Digest(key, "code:" + emailKey + ":" + (validFormat ? code : "invalid"));
        if (validFormat && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(challenge.CodeHash), Convert.FromHexString(supplied)))
            return true;
        challenge.Attempts++;
        await db.SaveChangesAsync(ct);
        return false;
    }

    public async Task<EmailOtpResult> VerifyAsync(string email, string? code, CancellationToken ct)
    {
        var key = Key();
        if (!Enabled || key == null)
        {
            logger.LogWarning("Email OTP verification is disabled or its HMAC key is missing or invalid.");
            return EmailOtpResult.Unavailable;
        }
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(ct);
            var valid = await IsValidChallengeAsync(Digest(key, "email:" + email), code, key, ct);
            await tx.CommitAsync(ct);
            return valid ? EmailOtpResult.Success : EmailOtpResult.Invalid;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (DbException or DbUpdateException or TimeoutException))
        {
            logger.LogWarning("Email OTP verification unavailable: {FailureType}.", ex.GetType().Name);
            return EmailOtpResult.Unavailable;
        }
    }

    public async Task<EmailOtpResult> RegisterAsync(User user, string? code, Func<string> hashPassword, CancellationToken ct)
    {
        var key = Key();
        if (key == null)
        {
            logger.LogWarning("Email OTP HMAC key is missing or invalid.");
            return EmailOtpResult.Unavailable;
        }
        var emailKey = Digest(key, "email:" + user.Email);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(ct);
            if (!await IsValidChallengeAsync(emailKey, code, key, ct))
            {
                await tx.CommitAsync(ct);
                return EmailOtpResult.Invalid;
            }
            if (await db.Users.AnyAsync(x => x.Email == user.Email, ct))
                return EmailOtpResult.EmailConflict;
            if (await db.Users.AnyAsync(x => x.Phone == user.Phone, ct))
                return EmailOtpResult.PhoneConflict;
            user.PasswordHash = hashPassword();
            var challenge = await db.EmailOtps.SingleAsync(x => x.EmailKey == emailKey, ct);
            db.EmailOtps.Remove(challenge);
            user.IsEmailVerified = true;
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return EmailOtpResult.Success;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
        {
            return EmailOtpResult.Conflict;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (DbException or DbUpdateException or TimeoutException))
        {
            logger.LogWarning("Email OTP registration unavailable: {FailureType}.", ex.GetType().Name);
            return EmailOtpResult.Unavailable;
        }
    }
}
