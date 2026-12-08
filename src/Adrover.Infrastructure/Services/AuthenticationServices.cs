using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Adrover.Domain.Entities;

namespace Adrover.Infrastructure.Services;

/// <summary>
/// JWT token generation and validation service
/// </summary>
public interface ITokenService
{
    string GenerateAccessToken(User user);
    string GenerateClientImpersonationToken(User client, Guid sessionId);
    string GenerateDriverAccessToken(Driver driver);
    string GenerateRefreshToken();
    ClaimsPrincipal? ValidateToken(string token);
    JwtSecurityToken? DecodeToken(string token);
}

public class TokenService : ITokenService
{
    private readonly string _secretKey;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly int _expirationMinutes;

    public TokenService(string secretKey, string issuer, string audience, int expirationMinutes = 15)
    {
        _secretKey = secretKey;
        _issuer = issuer;
        _audience = audience;
        _expirationMinutes = expirationMinutes;
    }

    public string GenerateAccessToken(User user)
    {
        return GenerateToken(new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Role, user.Role.ToString()),
            new("Phone", user.Phone)
        });
    }

    public string GenerateDriverAccessToken(Driver driver)
    {
        return GenerateToken(new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, driver.Id.ToString()),
            new(ClaimTypes.Email, driver.Email),
            new(ClaimTypes.Name, driver.FullName),
            new(ClaimTypes.Role, UserRole.Driver.ToString()),
            new("Phone", driver.Phone),
            new("driver_account", "true"),
            new("driver_version", GetDriverVersion(driver.PasswordHash))
        });
    }

    public string GenerateClientImpersonationToken(User client, Guid sessionId)
    {
        return GenerateToken(new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, client.Id.ToString()),
            new(ClaimTypes.Email, client.Email),
            new(ClaimTypes.Name, client.FullName),
            new(ClaimTypes.Role, UserRole.Client.ToString()),
            new("Phone", client.Phone),
            new("client_impersonation", sessionId.ToString())
        }, 15);
    }

    public static string GetDriverVersion(string passwordHash) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)));

    private string GenerateToken(List<Claim> claims, int? expirationMinutes = null)
    {
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secretKey));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(expirationMinutes ?? _expirationMinutes),
            signingCredentials: credentials
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string GenerateRefreshToken()
    {
        var randomNumber = new byte[32];
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        {
            rng.GetBytes(randomNumber);
        }
        return Convert.ToBase64String(randomNumber);
    }

    public ClaimsPrincipal? ValidateToken(string token)
    {
        try
        {
            var tokenHandler = new JwtSecurityTokenHandler();
            var key = Encoding.ASCII.GetBytes(_secretKey);

            var principal = tokenHandler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ValidateIssuer = true,
                ValidIssuer = _issuer,
                ValidateAudience = true,
                ValidAudience = _audience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero
            }, out SecurityToken validatedToken);

            return principal;
        }
        catch
        {
            return null;
        }
    }

    public JwtSecurityToken? DecodeToken(string token)
    {
        try
        {
            var tokenHandler = new JwtSecurityTokenHandler();
            var jwtToken = tokenHandler.ReadJwtToken(token);
            return jwtToken;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Password hashing and verification service
/// </summary>
public interface IPasswordService
{
    string HashPassword(string password);
    bool VerifyPassword(string password, string hash);
}

public class PasswordService : IPasswordService
{
    public string HashPassword(string password)
    {
        return BCrypt.Net.BCrypt.HashPassword(password);
    }

    public bool VerifyPassword(string password, string hash)
    {
        return BCrypt.Net.BCrypt.Verify(password, hash);
    }
}

/// <summary>
/// Email sending service using SMTP
/// </summary>
public interface IEmailService
{
    Task SendEmailAsync(string to, string subject, string body, bool isHtml = false);
    Task SendEmailAsync(string to, string cc, string subject, string body, bool isHtml = false);
}

public class EmailService : IEmailService
{
    private readonly string _smtpHost;
    private readonly int _smtpPort;
    private readonly string _smtpUsername;
    private readonly string _smtpPassword;
    private readonly string _fromEmail;
    private readonly string _fromName;

    public EmailService(string smtpHost, int smtpPort, string smtpUsername, string smtpPassword, string fromEmail, string fromName)
    {
        _smtpHost = smtpHost;
        _smtpPort = smtpPort;
        _smtpUsername = smtpUsername;
        _smtpPassword = smtpPassword;
        _fromEmail = fromEmail;
        _fromName = fromName;
    }

    public async Task SendEmailAsync(string to, string subject, string body, bool isHtml = false)
    {
        try
        {
            using (var client = new MailKit.Net.Smtp.SmtpClient())
            {
                await client.ConnectAsync(_smtpHost, _smtpPort, MailKit.Security.SecureSocketOptions.StartTls);
                await client.AuthenticateAsync(_smtpUsername, _smtpPassword);

                var message = new MimeKit.MimeMessage();
                message.From.Add(new MimeKit.MailboxAddress(_fromName, _fromEmail));
                message.To.Add(MimeKit.InternetAddress.Parse(to));
                message.Subject = subject;
                message.Body = new MimeKit.TextPart(isHtml ? "html" : "plain") { Text = body };

                client.Send(message);
                await client.DisconnectAsync(true);
            }
        }
        catch (Exception ex)
        {
            // Log error - in production, use proper logging
            System.Diagnostics.Debug.WriteLine($"Email send failed: {ex.Message}");
        }
    }

    public async Task SendEmailAsync(string to, string cc, string subject, string body, bool isHtml = false)
    {
        try
        {
            using (var client = new MailKit.Net.Smtp.SmtpClient())
            {
                await client.ConnectAsync(_smtpHost, _smtpPort, MailKit.Security.SecureSocketOptions.StartTls);
                await client.AuthenticateAsync(_smtpUsername, _smtpPassword);

                var message = new MimeKit.MimeMessage();
                message.From.Add(new MimeKit.MailboxAddress(_fromName, _fromEmail));
                message.To.Add(MimeKit.InternetAddress.Parse(to));
                message.Cc.Add(MimeKit.InternetAddress.Parse(cc));
                message.Subject = subject;
                message.Body = new MimeKit.TextPart(isHtml ? "html" : "plain") { Text = body };

                client.Send(message);
                await client.DisconnectAsync(true);
            }
        }
        catch (Exception ex)
        {
            // Log error - in production, use proper logging
            System.Diagnostics.Debug.WriteLine($"Email send failed: {ex.Message}");
        }
    }
}
