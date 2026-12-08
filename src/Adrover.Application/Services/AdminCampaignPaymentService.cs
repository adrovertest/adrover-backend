using Adrover.Application.Exceptions;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Adrover.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Adrover.Application.Services;

public sealed class AdminCampaignPaymentService(
    AdRoverDbContext db, IPaymentLinkGateway links, IPaymentGatewayService gateway,
    PaymentLinkEmailSender email, CampaignRefundService refunds, ILogger<AdminCampaignPaymentService> logger)
{
    private static string Reference(Guid adId) => $"link_{adId:N}";

    private async Task LockCampaign(Guid id) =>
        await db.Advertisements.FromSqlInterpolated(
            $"SELECT * FROM [Advertisements] WITH (UPDLOCK) WHERE [Id] = {id}").LoadAsync();

    private async Task<Advertisement> GetEligibleAsync(Guid id, Guid clientId)
    {
        var ad = await db.Advertisements.SingleOrDefaultAsync(a => a.Id == id && a.ClientId == clientId)
            ?? throw new ValidationException("Campaign not found for this client.");
        if (ad.Status != AdvertisementStatus.PendingApproval || ad.PaidAmount != 0 ||
            ad.ApprovalAmount <= 0 || string.IsNullOrWhiteSpace(ad.VideoUrl) || string.IsNullOrWhiteSpace(ad.ImageUrl))
            throw new ValidationException("The unpaid campaign must have both creative files and await approval.");
        return ad;
    }

    public async Task RecordCashAsync(Guid id, Guid clientId, Guid adminId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockCampaign(id);
        var existing = await db.Payments.SingleOrDefaultAsync(p => p.AdvertisementId == id);
        if (existing != null)
        {
            if (existing.UserId == clientId && existing.PaymentMethod == "Cash" && existing.Status == PaymentStatus.Completed)
                return;
            throw new ValidationException("A payment already exists. Reconcile it before recording cash.");
        }
        var ad = await GetEligibleAsync(id, clientId);
        var payment = new Payment
        {
            Id = Guid.NewGuid(), UserId = clientId, AdvertisementId = id,
            OrderId = $"cash_{Guid.NewGuid():N}", Amount = ad.ApprovalAmount, Currency = "INR",
            Status = PaymentStatus.Completed, PaymentMethod = "Cash",
            Description = "Cash payment recorded by admin", CreatedAt = DateTime.UtcNow, ProcessedAt = DateTime.UtcNow
        };
        db.Payments.Add(payment);
        ad.PaymentId = payment.Id;
        ad.PaidAmount = payment.Amount;
        ad.UpdatedAt = DateTime.UtcNow;
        await ContentProcessingQueue.EnqueueIfReadyAsync(db, ad, payment);
        Audit(adminId, "Recorded cash payment", id);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task<Payment> CreateLinkAsync(Guid id, Guid clientId, Guid adminId)
    {
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await LockCampaign(id);
            var ad = await GetEligibleAsync(id, clientId);
            var payment = await db.Payments.SingleOrDefaultAsync(p => p.AdvertisementId == id);
            if (payment == null)
            {
                var paise = ad.ApprovalAmount * 100m;
                if (paise != decimal.Truncate(paise) || paise > int.MaxValue)
                    throw new ValidationException("Campaign amount cannot be represented in paise.");
                db.Payments.Add(new Payment
                {
                    Id = Guid.NewGuid(), UserId = clientId, AdvertisementId = id,
                    OrderId = Reference(id), Amount = ad.ApprovalAmount, Currency = "INR",
                    Status = PaymentStatus.Pending, PaymentMethod = "PaymentLink",
                    Description = "Campaign payment link", CreatedAt = DateTime.UtcNow
                });
                Audit(adminId, "Started campaign payment link", id);
                await db.SaveChangesAsync();
            }
            else if (payment.PaymentLinkId == null && payment.OrderId != Reference(id))
                throw new ValidationException("A payment already exists. Reconcile it before creating a link.");
            await tx.CommitAsync();
        }

        Payment saved;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await LockCampaign(id);
            await GetEligibleAsync(id, clientId);
            saved = await db.Payments.SingleAsync(p => p.AdvertisementId == id);
            if (saved.PaymentLinkId == null)
            {
                var client = await db.Users.AsNoTracking().SingleAsync(u => u.Id == clientId);
                var link = await links.FindByReferenceAsync(Reference(id))
                    ?? await links.CreateLinkAsync(decimal.ToInt32(saved.Amount * 100m), Reference(id),
                        $"Adrover campaign {id:N}", client.Email, client.FullName);
                ValidateLink(saved, link);
                saved.PaymentLinkId = link.Id;
                saved.PaymentLinkUrl = link.Url;
                saved.PaymentLinkStatus = link.Status;
                Audit(adminId, "Created campaign payment link", id);
                await db.SaveChangesAsync();
            }
            await tx.CommitAsync();
        }

        if (saved.PaymentLinkEmailSentAt == null)
        {
            var link = await links.GetLinkAsync(saved.PaymentLinkId!);
            ValidateLink(saved, link);
            if (link.Status != "created")
                throw new ValidationException($"The payment link is {link.Status}. Refresh its status before continuing.");
            var client = await db.Users.AsNoTracking().SingleAsync(u => u.Id == clientId);
            var ad = await db.Advertisements.AsNoTracking().SingleAsync(a => a.Id == id);
            try
            {
                await email.SendAsync(client.Email, ad.Name, saved.PaymentLinkUrl!);
            }
            catch (Exception ex) when (ex is MailKit.ServiceNotConnectedException or MailKit.Security.AuthenticationException
                or MailKit.Net.Smtp.SmtpCommandException or MailKit.Net.Smtp.SmtpProtocolException
                or System.Net.Sockets.SocketException or IOException or InvalidOperationException)
            {
                logger.LogError(ex, "Payment link email failed for campaign {CampaignId}", id);
                throw new ValidationException("The payment link was saved, but email delivery failed. Retry to send the same link.");
            }
            saved.PaymentLinkEmailSentAt = DateTime.UtcNow;
            Audit(adminId, "Emailed campaign payment link", id);
            await db.SaveChangesAsync();
        }
        return saved;
    }

    private static void ValidateLink(Payment payment, RazorpayPaymentLink link)
    {
        if (payment.AdvertisementId is not Guid id || link.ReferenceId != Reference(id) ||
            link.Amount != decimal.ToInt32(payment.Amount * 100m) || link.Currency != payment.Currency ||
            (payment.PaymentLinkId != null && payment.PaymentLinkId != link.Id))
            throw new ValidationException("Razorpay payment link details do not match the saved campaign.");
    }

    public async Task SynchronizeLinkAsync(Guid id, string linkId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockCampaign(id);
        var payment = await db.Payments.SingleOrDefaultAsync(p => p.AdvertisementId == id)
            ?? throw new ValidationException("Campaign payment record not found.");
        var link = await links.GetLinkAsync(linkId);
        ValidateLink(payment, link);
        if (payment.PaymentLinkId == null && payment.OrderId != Reference(id))
            throw new ValidationException("This payment is not a payment link.");
        payment.PaymentLinkId = link.Id;
        payment.PaymentLinkUrl = link.Url;
        payment.PaymentLinkStatus = link.Status;
        if (payment.Status == PaymentStatus.Refunded)
        {
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return;
        }
        if (link.Status == "paid")
        {
            if (string.IsNullOrWhiteSpace(link.CapturedPaymentId) || string.IsNullOrWhiteSpace(link.OrderId))
                throw new ValidationException("Paid link has no captured payment details.");
            var captured = await gateway.GetPaymentDetailsAsync(link.CapturedPaymentId);
            if (captured.Id != link.CapturedPaymentId || captured.OrderId != link.OrderId ||
                captured.Amount != link.Amount || captured.Currency != link.Currency || captured.Status != "captured")
                throw new ValidationException("Captured payment does not match the payment link.");
            payment.OrderId = captured.OrderId;
            payment.PaymentId = captured.Id;
            payment.PaymentMethod = captured.Method;
            payment.Status = PaymentStatus.Completed;
            payment.ProcessedAt ??= DateTime.UtcNow;
            var ad = await db.Advertisements.SingleAsync(a => a.Id == id);
            ad.PaymentId = payment.Id;
            ad.PaidAmount = payment.Amount;
            ad.UpdatedAt = DateTime.UtcNow;
            if (ad.Status == AdvertisementStatus.Rejected)
                await refunds.RefundAsync(ad, submit: true);
            else
                await ContentProcessingQueue.EnqueueIfReadyAsync(db, ad, payment);
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task RecordCashRefundAsync(Guid id, Guid adminId, string note)
    {
        if (string.IsNullOrWhiteSpace(note) || note.Trim().Length > 500)
            throw new ValidationException("Provide a cash refund reference or note of at most 500 characters.");
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockCampaign(id);
        var payment = await db.Payments.SingleOrDefaultAsync(p => p.AdvertisementId == id && p.PaymentMethod == "Cash")
            ?? throw new ValidationException("No cash payment is recorded for this campaign.");
        if (payment.Status == PaymentStatus.Refunded) return;
        if (payment.Status != PaymentStatus.Completed)
            throw new ValidationException("This cash payment cannot be marked refunded.");
        var ad = await db.Advertisements.SingleAsync(a => a.Id == id);
        CampaignSetup.EnsureNotStarted(ad);
        if (ad.Status is not (AdvertisementStatus.PendingApproval or AdvertisementStatus.Approved) ||
            await db.AdScreenAllocations.AnyAsync(a => a.AdvertisementId == id &&
                (a.Status == "Sent" || a.Status == "Submitting" || a.Status == "Unconfirmed")))
            throw new ValidationException("Reconcile external schedules before recording a cash refund.");
        payment.Status = PaymentStatus.Refunded;
        payment.Metadata = new(payment.Metadata) { ["cashRefundNote"] = note.Trim() };
        ad.ReadyForScheduling = false;
        Audit(adminId, "Recorded manual cash refund", id);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private void Audit(Guid adminId, string action, Guid adId) => db.AuditLogs.Add(new AuditLog
    {
        Id = Guid.NewGuid(), UserId = adminId, Action = action,
        EntityName = "Advertisement", EntityId = adId.ToString(), CreatedAt = DateTime.UtcNow
    });
}
