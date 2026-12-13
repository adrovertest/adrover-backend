using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Adrover.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Api.Services;

public interface IPasswordResetSender
{
    Task SendResetAsync(string email, string code, CancellationToken cancellationToken);
}

public enum PasswordResetResult { Success, Invalid, Throttled, Unavailable }

public sealed class PasswordResetService(AdRoverDbContext db, IConfiguration configuration,
    IPasswordResetSender sender, IPasswordService passwords, TimeProvider clock, ILogger<PasswordResetService> logger)
{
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
        "DECLARE @result int; EXEC @result = sp_getapplock @Resource = 'AdroverPasswordReset', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000; IF @result < 0 THROW 51000, 'Password reset lock unavailable', 1;", ct);

    public async Task<PasswordResetResult> SendAsync(string email, string ip, CancellationToken ct)
    {
        var key = Key();
        if (key == null)
        {
            logger.LogWarning("Password reset HMAC key is missing or invalid.");
            return PasswordResetResult.Unavailable;
        }
        var emailKey = Digest(key, "reset-email:" + email);
        var ipKey = Digest(key, "reset-ip:" + ip);
        var resource = "AdroverResetSend:" + emailKey;
        var acquired = false;
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText = "DECLARE @result int; EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 20000; SELECT @result;";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@resource";
                parameter.Value = resource;
                command.Parameters.Add(parameter);
                if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) < 0) throw new TimeoutException("Password reset delivery lock unavailable.");
                acquired = true;
            }
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var id = Guid.NewGuid();
            bool eligible;
            await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
            {
                await LockAsync(ct);
                var now = clock.GetUtcNow().UtcDateTime;
                if (await db.EmailOtpSends.CountAsync(x => x.EmailKey == emailKey && x.CreatedAt > now.AddMinutes(-15), ct) >= 3 ||
                    await db.EmailOtpSends.CountAsync(x => x.IpKey == ipKey && x.CreatedAt > now.AddHours(-1), ct) >= 20)
                    return PasswordResetResult.Throttled;
                await db.EmailOtpSends.Where(x => x.CreatedAt < now.AddHours(-24)).ExecuteDeleteAsync(ct);
                db.EmailOtpSends.Add(new EmailOtpSend { Id = Guid.NewGuid(), EmailKey = emailKey, IpKey = ipKey, CreatedAt = now });
                eligible = await db.Users.AnyAsync(x => x.Email == email && x.Role == UserRole.Client && x.IsActive, ct);
                if (eligible)
                {
                    var challenge = await db.EmailOtps.SingleOrDefaultAsync(x => x.EmailKey == emailKey, ct);
                    if (challenge == null)
                    {
                        challenge = new EmailOtp { EmailKey = emailKey };
                        db.EmailOtps.Add(challenge);
                    }
                    var hash = Digest(key, "reset-code:" + emailKey + ":" + code);
                    while (challenge.CodeHash == hash)
                    {
                        code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                        hash = Digest(key, "reset-code:" + emailKey + ":" + code);
                    }
                    challenge.Id = id;
                    challenge.CodeHash = hash;
                    challenge.ExpiresAt = now.AddMinutes(10);
                    challenge.Attempts = 0;
                }
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            if (!eligible) return PasswordResetResult.Success;
            try
            {
                await sender.SendResetAsync(email, code, ct);
                return PasswordResetResult.Success;
            }
            catch (Exception ex) when (ex is SmtpConfigurationException or MailKit.Net.Smtp.SmtpCommandException or MailKit.Net.Smtp.SmtpProtocolException or MailKit.Security.AuthenticationException or MailKit.Security.SslHandshakeException or MailKit.ServiceNotConnectedException or MailKit.ServiceNotAuthenticatedException or IOException or SocketException or TimeoutException or OperationCanceledException)
            {
                logger.LogWarning("Password reset email failed: {FailureType}.", ex.GetType().Name);
                await db.EmailOtps.Where(x => x.EmailKey == emailKey && x.Id == id).ExecuteDeleteAsync(CancellationToken.None);
                if (ct.IsCancellationRequested) throw;
                return PasswordResetResult.Unavailable;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (DbException or DbUpdateException or TimeoutException))
        {
            logger.LogWarning("Password reset storage unavailable: {FailureType}.", ex.GetType().Name);
            return PasswordResetResult.Unavailable;
        }
        finally
        {
            if (acquired && db.Database.GetDbConnection().State == ConnectionState.Open)
            {
                try { await db.Database.ExecuteSqlInterpolatedAsync($"EXEC sp_releaseapplock @Resource={resource}, @LockOwner='Session'", CancellationToken.None); }
                catch (Exception ex) when (ex is DbException or TimeoutException) { logger.LogWarning("Password reset lock release failed: {FailureType}.", ex.GetType().Name); }
            }
            await db.Database.CloseConnectionAsync();
        }
    }

    public async Task<PasswordResetResult> CompleteAsync(string email, string code, string newPassword, CancellationToken ct)
    {
        var key = Key();
        if (key == null) return PasswordResetResult.Unavailable;
        var emailKey = Digest(key, "reset-email:" + email);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(ct);
            var challenge = await db.EmailOtps.SingleOrDefaultAsync(x => x.EmailKey == emailKey, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            if (challenge == null || challenge.ExpiresAt <= now || challenge.Attempts >= 5) return PasswordResetResult.Invalid;
            var validFormat = code.Length == 6 && code.All(c => c >= '0' && c <= '9');
            var supplied = Digest(key, "reset-code:" + emailKey + ":" + (validFormat ? code : "invalid"));
            if (!validFormat || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(challenge.CodeHash), Convert.FromHexString(supplied)))
            {
                challenge.Attempts++;
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return PasswordResetResult.Invalid;
            }
            var user = await db.Users.SingleOrDefaultAsync(x => x.Email == email && x.Role == UserRole.Client && x.IsActive, ct);
            if (user == null) return PasswordResetResult.Invalid;
            user.PasswordHash = passwords.HashPassword(newPassword);
            user.UpdatedAt = now;
            await db.RefreshTokens.Where(x => x.UserId == user.Id && x.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
            db.EmailOtps.Remove(challenge);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return PasswordResetResult.Success;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (DbException or DbUpdateException or TimeoutException))
        {
            logger.LogWarning("Password reset completion unavailable: {FailureType}.", ex.GetType().Name);
            return PasswordResetResult.Unavailable;
        }
    }
}
