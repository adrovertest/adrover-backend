using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Adrover.Application.DTOs;
using Adrover.Application.DTOs.Advertisement;
using Adrover.Application.DTOs.Auth;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Adrover.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Api.Controllers;

[ApiController]
[Route("api/admin")]
[Authorize(Policy = "SuperAdminOnly")]
public class AdminProvisioningController(
    AdRoverDbContext db,
    IPasswordService passwords,
    IValidator<RegisterRequest> validator) : ControllerBase
{
    private Guid AdminId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        ? id : throw new Adrover.Domain.Exceptions.AuthenticationException("Invalid admin session.");

    [HttpPost("accounts")]
    public async Task<IActionResult> CreateAccount(AdminAccountRequest request, CancellationToken ct)
    {
        var adminId = AdminId;
        if ((request.Role != "Client" && request.Role != "SuperAdmin") || request.Advertisement != null)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Choose a client or SuperAdmin account." });

        request.Email = request.Email.Trim();
        request.Phone = request.Phone.Trim();
        request.FullName = request.FullName.Trim();
        if (request.Role == "Client" &&
            (string.IsNullOrWhiteSpace(request.BusinessName) || request.BusinessName.Trim().Length > 150 ||
             string.IsNullOrWhiteSpace(request.PreferredServiceArea) || request.PreferredServiceArea.Trim().Length > 120))
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter the client's business and preferred service area." });
        var result = await validator.ValidateAsync(request, ct);
        if (Encoding.UTF8.GetByteCount(request.Password) > 72)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Password must not exceed 72 UTF-8 bytes." });
        if (!result.IsValid || request.Email.Length > 255 || request.FullName.Length > 255)
            return BadRequest(new ApiResponse<object>
            {
                Success = false,
                Message = "Please check the account details.",
                Errors = result.Errors.Select(error => error.ErrorMessage).ToList()
            });

        var normalizedEmail = request.Email.ToLowerInvariant();
        if (await db.Users.AnyAsync(user => user.Email.ToLower() == normalizedEmail || user.Phone == request.Phone, ct))
            return Conflict(new ApiResponse<object> { Success = false, Message = "An account with this email or phone already exists." });

        var now = DateTime.UtcNow;
        var user = new User
        {
            Id = Guid.NewGuid(), Email = request.Email, Phone = request.Phone,
            FullName = request.FullName, PasswordHash = passwords.HashPassword(request.Password),
            Role = request.Role == "SuperAdmin" ? UserRole.SuperAdmin : UserRole.Client,
            BusinessName = request.Role == "Client" ? request.BusinessName!.Trim() : null,
            PreferredServiceArea = request.Role == "Client" ? request.PreferredServiceArea!.Trim() : null,
            IsActive = true, CreatedAt = now
        };
        db.Users.Add(user);
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), UserId = adminId, Action = $"Created {user.Role} account",
            EntityName = "User", EntityId = user.Id.ToString(), CreatedAt = now
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Conflict(new ApiResponse<object> { Success = false, Message = "An account with this email or phone already exists." });
        }
        return Ok(new ApiResponse<object>
        {
            Success = true, Data = new { user.Id, Role = user.Role.ToString() },
            Message = "Account created successfully."
        });
    }

    [HttpPost("clients/{clientId:guid}/advertisements/drafts")]
    public async Task<IActionResult> CreateDraft(Guid clientId, AdminCampaignDraftRequest request, CancellationToken ct)
    {
        var adminId = AdminId;
        if (!await db.Users.AnyAsync(user => user.Id == clientId && user.Role == UserRole.Client && user.IsActive, ct))
            return NotFound(new ApiResponse<object> { Success = false, Message = "Active client not found." });

        var progress = new RegistrationDraftRequest
        {
            Id = Guid.NewGuid(), Name = request.Name.Trim(), Brand = request.Brand.Trim(),
            TargetArea = request.TargetArea.Trim(), VideoDurationSeconds = request.VideoDurationSeconds
        };
        var ad = progress.CreateAdvertisement(clientId);
        db.Advertisements.Add(ad);
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), UserId = adminId, Action = "Created client campaign draft",
            EntityName = "Advertisement", EntityId = ad.Id.ToString(), CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return Ok(new ApiResponse<object>
        {
            Success = true, Data = new { ad.Id, Status = ad.Status.ToString(), ad.ClientId },
            Message = "Campaign draft created."
        });
    }
}

public class AdminAccountRequest : RegisterRequest
{
    public string? BusinessName { get; set; }
    public string? PreferredServiceArea { get; set; }
}

public class AdminCampaignDraftRequest
{
    [Required, MaxLength(200)] public string Name { get; set; } = string.Empty;
    [Required, MaxLength(255)] public string Brand { get; set; } = string.Empty;
    [Required, MaxLength(500)] public string TargetArea { get; set; } = string.Empty;
    [Range(typeof(decimal), "0.01", "86400")] public decimal VideoDurationSeconds { get; set; }
}
