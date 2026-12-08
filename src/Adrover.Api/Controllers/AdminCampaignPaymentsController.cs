using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Adrover.Application.DTOs;
using ValidationException = Adrover.Application.Exceptions.ValidationException;
using Adrover.Application.Services;
using Adrover.Data.Context;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Api.Controllers;

[ApiController]
public class AdminCampaignPaymentsController(
    AdRoverDbContext db, AdminCampaignPaymentService payments) : ControllerBase
{
    private async Task<(Guid ClientId, Guid AdminId)?> GetAccessAsync()
    {
        if (!Guid.TryParse(User.FindFirstValue("client_impersonation"), out var sessionId) ||
            !Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var clientId))
            return null;
        var session = await db.ClientImpersonationSessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId && s.ClientId == clientId);
        return session == null ? null : (clientId, session.AdminId);
    }

    [HttpPost("api/client-access/payments/{id:guid}/cash")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> RecordCash(Guid id)
    {
        var access = await GetAccessAsync();
        if (access == null) return Forbid();
        try
        {
            await payments.RecordCashAsync(id, access.Value.ClientId, access.Value.AdminId);
            return Ok(new ApiResponse<object> { Success = true, Message = "Cash payment recorded." });
        }
        catch (ValidationException ex)
        {
            return BadRequest(new ApiResponse<object> { Success = false, Message = ex.Message });
        }
    }

    [HttpPost("api/client-access/payments/{id:guid}/link")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> CreateLink(Guid id)
    {
        var access = await GetAccessAsync();
        if (access == null) return Forbid();
        try
        {
            var payment = await payments.CreateLinkAsync(id, access.Value.ClientId, access.Value.AdminId);
            return Ok(new ApiResponse<object>
            {
                Success = true, Data = new { payment.PaymentLinkUrl, payment.PaymentLinkEmailSentAt, Status = payment.Status.ToString() },
                Message = "Payment link saved and accepted by the mail server."
            });
        }
        catch (ValidationException ex)
        {
            return BadRequest(new ApiResponse<object> { Success = false, Message = ex.Message });
        }
    }

    [HttpGet("api/client-access/payments/{id:guid}/link")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> GetLink(Guid id)
    {
        var access = await GetAccessAsync();
        if (access == null) return Forbid();
        var payment = await db.Payments.AsNoTracking()
            .SingleOrDefaultAsync(p => p.AdvertisementId == id && p.UserId == access.Value.ClientId);
        Response.Headers.CacheControl = "no-store";
        return Ok(new ApiResponse<object>
        {
            Success = true, Data = payment == null ? null : new
            {
                payment.PaymentLinkUrl, payment.PaymentLinkEmailSentAt, payment.PaymentLinkStatus,
                Status = payment.Status.ToString(), payment.PaymentMethod,
                IsPaymentLink = payment.PaymentLinkId != null || payment.OrderId == $"link_{id:N}"
            }
        });
    }

    [HttpPost("api/client-access/payments/{id:guid}/link/refresh")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> RefreshLink(Guid id)
    {
        var access = await GetAccessAsync();
        if (access == null) return Forbid();
        var linkId = await db.Payments.AsNoTracking()
            .Where(p => p.AdvertisementId == id && p.UserId == access.Value.ClientId)
            .Select(p => p.PaymentLinkId).SingleOrDefaultAsync();
        if (linkId == null) return NotFound(new ApiResponse<object> { Success = false, Message = "Payment link not found." });
        try
        {
            await payments.SynchronizeLinkAsync(id, linkId);
            return await GetLink(id);
        }
        catch (ValidationException ex)
        {
            return BadRequest(new ApiResponse<object> { Success = false, Message = ex.Message });
        }
    }

    [HttpPost("api/admin/advertisements/{id:guid}/cash-refund")]
    [Authorize(Policy = "SuperAdminOnly")]
    public async Task<IActionResult> RecordCashRefund(Guid id, CashRefundRequest request)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminId)) return Unauthorized();
        try
        {
            await payments.RecordCashRefundAsync(id, adminId, request.Note);
            return Ok(new ApiResponse<object> { Success = true, Message = "Manual cash refund recorded." });
        }
        catch (ValidationException ex)
        {
            return BadRequest(new ApiResponse<object> { Success = false, Message = ex.Message });
        }
    }
}

public sealed class CashRefundRequest
{
    [Required, MaxLength(500)] public string Note { get; set; } = string.Empty;
}
