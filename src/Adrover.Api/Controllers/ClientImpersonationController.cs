using System.Security.Claims;
using System.Text;
using Adrover.Application.DTOs;
using Adrover.Application.DTOs.Auth;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Adrover.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Api.Controllers;

[ApiController]
[Route("api/client-access")]
public class ClientImpersonationController(
    AdRoverDbContext db,
    ITokenService tokens,
    IPasswordService passwords,
    IValidator<RegisterRequest> validator) : ControllerBase
{
    [HttpPost("{clientId:guid}")]
    [Authorize(Policy = "SuperAdminOnly")]
    [EnableRateLimiting("client-access")]
    public async Task<IActionResult> Start(Guid clientId, ClientAccessRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminId))
            return Unauthorized();
        var admin = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == adminId, ct);
        var client = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == clientId, ct);
        if (admin == null || !admin.IsActive || admin.Role != UserRole.SuperAdmin)
            return Forbid();
        if (!passwords.VerifyPassword(request.AdminPassword, admin.PasswordHash))
            return Unauthorized(new ApiResponse<object> { Success = false, Message = "Your admin password is incorrect." });
        if (client == null || !client.IsActive || client.Role != UserRole.Client)
            return NotFound(new ApiResponse<object> { Success = false, Message = "Active client not found." });

        var now = DateTime.UtcNow;
        var session = new ClientImpersonationSession
        {
            Id = Guid.NewGuid(), AdminId = adminId, ClientId = clientId,
            AdminVersion = TokenService.GetDriverVersion(admin.PasswordHash),
            CreatedAt = now, ExpiresAt = now.AddMinutes(15)
        };
        db.ClientImpersonationSessions.Add(session);
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), UserId = adminId, Action = "Started client access",
            EntityName = "User", EntityId = clientId.ToString(), CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        return Ok(new ApiResponse<object>
        {
            Success = true,
            Data = new { AccessToken = tokens.GenerateClientImpersonationToken(client, session.Id), ClientId = client.Id,
                client.Email, client.FullName, session.ExpiresAt }
        });
    }

    [HttpPost("end")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> End(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("client_impersonation"), out var sessionId))
            return Forbid();
        var session = await db.ClientImpersonationSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session == null) return NotFound();
        session.EndedAt = DateTime.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), UserId = session.AdminId, Action = "Ended client access",
            EntityName = "User", EntityId = session.ClientId.ToString(), CreatedAt = session.EndedAt.Value
        });
        await db.SaveChangesAsync(ct);
        return Ok(new ApiResponse<object> { Success = true, Message = "Client access ended." });
    }

    [HttpPost("change-password")]
    [Authorize(Roles = "Client")]
    [EnableRateLimiting("client-access")]
    public async Task<IActionResult> ChangePassword(AdminClientPasswordRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("client_impersonation"), out var sessionId))
            return Forbid();
        var session = await db.ClientImpersonationSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session == null) return NotFound();
        var admin = await db.Users.SingleAsync(u => u.Id == session.AdminId, ct);
        var client = await db.Users.SingleAsync(u => u.Id == session.ClientId, ct);
        if (!passwords.VerifyPassword(request.AdminPassword, admin.PasswordHash))
            return Unauthorized(new ApiResponse<object> { Success = false, Message = "Your admin password is incorrect." });
        var validation = await validator.ValidateAsync(new RegisterRequest
        {
            Email = client.Email, Phone = client.Phone, FullName = client.FullName,
            Password = request.NewPassword, Role = "Client"
        }, ct);
        var passwordErrors = validation.Errors.Where(e => e.PropertyName == nameof(RegisterRequest.Password)).ToList();
        if (passwordErrors.Count > 0 || Encoding.UTF8.GetByteCount(request.NewPassword) > 72)
            return BadRequest(new ApiResponse<object>
            {
                Success = false, Message = "Choose a valid password of at most 72 UTF-8 bytes.",
                Errors = passwordErrors.Select(e => e.ErrorMessage).ToList()
            });
        client.PasswordHash = passwords.HashPassword(request.NewPassword);
        client.UpdatedAt = DateTime.UtcNow;
        var refreshTokens = await db.RefreshTokens.Where(t => t.UserId == client.Id && t.RevokedAt == null).ToListAsync(ct);
        foreach (var token in refreshTokens) token.RevokedAt = DateTime.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), UserId = admin.Id, Action = "Changed client password",
            EntityName = "User", EntityId = client.Id.ToString(), CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return Ok(new ApiResponse<object> { Success = true, Message = "Password changed. Existing refresh sessions were revoked." });
    }
}

public class AdminClientPasswordRequest
{
    [System.ComponentModel.DataAnnotations.Required] public string AdminPassword { get; set; } = string.Empty;
    [System.ComponentModel.DataAnnotations.Required] public string NewPassword { get; set; } = string.Empty;
}

public class ClientAccessRequest
{
    [System.ComponentModel.DataAnnotations.Required] public string AdminPassword { get; set; } = string.Empty;
}
