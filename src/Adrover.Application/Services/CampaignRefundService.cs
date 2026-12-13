using System.Text.Json;
using Adrover.Application.DTOs.Advertisement;
using Adrover.Application.Exceptions;
using Adrover.Data.Context;
using Adrover.Domain.Entities;
using Adrover.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Adrover.Application.Services;

public sealed class CampaignRefundService(
    AdRoverDbContext db, IPaymentGatewayService gateway, ILogger<CampaignRefundService> logger)
{
    private const string StatusKey = "rejectionRefundStatus";
    private const string IdKey = "rejectionRefundId";
    private const string ErrorKey = "rejectionRefundError";

    public async Task SubmitAsync(Guid id)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Advertisements.FromSqlInterpolated(
            $"SELECT * FROM [Advertisements] WITH (UPDLOCK) WHERE [Id] = {id}").LoadAsync();
        var ad = await db.Advertisements.SingleAsync(a => a.Id == id);
        await RefundAsync(ad, submit: true);
        await transaction.CommitAsync();
    }

    // Callers hold the campaign UPDLOCK through commit, including payment callbacks.
    public async Task RefundAsync(Advertisement ad, bool submit)
    {
        if (ad.Status != AdvertisementStatus.Rejected) return;
        var payments = await db.Payments.Where(p => p.AdvertisementId == ad.Id).ToListAsync();
        foreach (var payment in payments.Where(p => p.Status is PaymentStatus.Completed or PaymentStatus.Refunded))
        {
            if (payment.Status == PaymentStatus.Refunded)
            {
                SetOutcome(payment, "Processed", null);
                continue;
            }
            if (!submit && !payment.Metadata.ContainsKey(IdKey)) continue;
            try
            {
                if (string.IsNullOrWhiteSpace(payment.PaymentId))
                    throw new ValidationException("The captured Razorpay payment ID is missing. Reconcile this payment before refunding.");
                var paise = payment.Amount * 100m;
                if (paise <= 0 || paise != decimal.Truncate(paise) || paise > int.MaxValue
                    || payment.Currency != "INR")
                    throw new ValidationException("The payment is not a valid INR Razorpay refund amount.");
                RazorpayRefund refund;
                if (payment.Metadata.TryGetValue(IdKey, out var refundId))
                {
                    refund = await gateway.GetRefundAsync(payment.PaymentId, refundId);
                }
                else
                {
                    var captured = await gateway.GetPaymentDetailsAsync(payment.PaymentId);
                    if (captured.Id != payment.PaymentId || captured.OrderId != payment.OrderId
                        || captured.Amount != (int)paise || captured.Currency != payment.Currency)
                        throw new ValidationException("Razorpay payment details do not match the saved payment. Reconcile before refunding.");
                    if (captured.Status is not ("captured" or "refunded"))
                        throw new ValidationException("Razorpay has not captured this payment. Reconcile its status before refunding.");
                    // This key and payload never change, including after a timeout or database rollback.
                    refund = await gateway.RefundPaymentAsync(payment.PaymentId, (int)paise, $"reject_{payment.Id:N}");
                }
                if (string.IsNullOrWhiteSpace(refund.Id) || refund.PaymentId != payment.PaymentId
                    || refund.Amount != (int)paise || refund.Currency != payment.Currency)
                    throw new JsonException("The provider refund does not match the saved payment.");
                payment.Metadata = new(payment.Metadata) { [IdKey] = refund.Id };
                switch (refund.Status)
                {
                    case "processed":
                        payment.Status = PaymentStatus.Refunded;
                        SetOutcome(payment, "Processed", null);
                        break;
                    case "pending":
                        SetOutcome(payment, "Pending", null);
                        break;
                    case "failed":
                        SetOutcome(payment, "Failed", "Razorpay reports a failed refund. Resolve it in Razorpay; do not create another refund blindly.");
                        break;
                    default:
                        throw new JsonException("Unrecognized Razorpay refund status.");
                }
            }
            catch (ValidationException ex)
            {
                logger.LogWarning("Cannot refund payment {PaymentId}: {Reason}", payment.Id, ex.Message);
                SetOutcome(payment, "Failed", ex.Message);
            }
            catch (HttpRequestException ex) when (ex.StatusCode.HasValue
                && (int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500 && (int)ex.StatusCode != 409
                && (int)ex.StatusCode != 408 && (int)ex.StatusCode != 429)
            {
                logger.LogWarning(ex, "Razorpay rejected refund request for payment {PaymentId}.", payment.Id);
                SetOutcome(payment, "Failed", "Razorpay rejected the refund request. Check credentials, balance and payment/refund details before retrying.");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                logger.LogWarning(ex, "Refund outcome unconfirmed for payment {PaymentId}.", payment.Id);
                SetOutcome(payment, "Unknown", "Refund outcome is unconfirmed. Refresh or retry using this same rejection; its refund key is reused.");
            }
            catch (InvalidOperationException ex) when (ex.Message == "Razorpay API credentials are not configured.")
            {
                logger.LogError(ex, "Razorpay refund configuration is missing.");
                SetOutcome(payment, "Failed", "Razorpay API credentials are not configured. Configure them and retry the rejection refund.");
            }
        }
        // PaidAmount remains the captured amount for historical billing; refunds live on payments.
        await db.SaveChangesAsync();
    }

    public async Task<CampaignRefundSummaryDto> GetSummaryAsync(Guid id, bool refresh)
    {
        var status = await db.Advertisements.AsNoTracking().Where(a => a.Id == id)
            .Select(a => (AdvertisementStatus?)a.Status).SingleOrDefaultAsync()
            ?? throw new NotFoundException("Advertisement not found.");
        // Only rejected campaigns have refunds to refresh; everything else is a plain read.
        if (status != AdvertisementStatus.Rejected) return await ReadSummaryAsync(id, status);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Advertisements.FromSqlInterpolated(
            $"SELECT * FROM [Advertisements] WITH (UPDLOCK) WHERE [Id] = {id}").LoadAsync();
        var ad = await db.Advertisements.SingleOrDefaultAsync(a => a.Id == id)
            ?? throw new NotFoundException("Advertisement not found.");
        if (refresh) await RefundAsync(ad, submit: false);
        var summary = await ReadSummaryAsync(id, ad.Status);
        await transaction.CommitAsync();
        return summary;
    }

    private async Task<CampaignRefundSummaryDto> ReadSummaryAsync(Guid id, AdvertisementStatus status)
    {
        var payments = await db.Payments.AsNoTracking().Where(p => p.AdvertisementId == id
            && (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.Refunded))
            .OrderBy(p => p.CreatedAt).ToListAsync();
        return new()
        {
            AdvertisementId = id,
            AdvertisementStatus = status.ToString(),
            Refunds = payments.Select(p => new CampaignRefundDto
            {
                PaymentRecordId = p.Id, Amount = p.Amount, Currency = p.Currency, PaymentMethod = p.PaymentMethod,
                RefundId = p.Metadata.GetValueOrDefault(IdKey),
                Status = p.Status == PaymentStatus.Refunded ? "Processed" : p.Metadata.GetValueOrDefault(StatusKey) ?? "NotRequested",
                Error = p.Metadata.GetValueOrDefault(ErrorKey)
            }).ToList()
        };
    }

    public async Task ProcessWebhookAsync(string paymentId, string refundId)
    {
        var campaignId = await db.Payments.Where(p => p.PaymentId == paymentId)
            .Select(p => p.AdvertisementId).SingleOrDefaultAsync();
        if (!campaignId.HasValue) throw new NotFoundException("Refund payment not found.");
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Advertisements.FromSqlInterpolated(
            $"SELECT * FROM [Advertisements] WITH (UPDLOCK) WHERE [Id] = {campaignId.Value}").LoadAsync();
        var ad = await db.Advertisements.SingleAsync(a => a.Id == campaignId.Value);
        if (ad.Status != AdvertisementStatus.Rejected) return;
        var payment = await db.Payments.SingleAsync(p => p.PaymentId == paymentId);
        var refund = await gateway.GetRefundAsync(paymentId, refundId);
        if (refund.Id != refundId || refund.PaymentId != paymentId
            || refund.Amount != payment.Amount * 100m || refund.Currency != payment.Currency)
            throw new ValidationException("Refund webhook does not match the captured payment.");
        if (payment.Metadata.TryGetValue(IdKey, out var savedId) && savedId != refundId)
            throw new ValidationException("Refund ID differs from the original rejection refund. Reconcile in Razorpay.");
        payment.Metadata = new(payment.Metadata) { [IdKey] = refundId };
        // A provider can resolve a previously failed refund; fetch its authoritative state again.
        payment.Metadata.Remove(StatusKey);
        await RefundAsync(ad, submit: false);
        await transaction.CommitAsync();
    }

    private static void SetOutcome(Payment payment, string status, string? error)
    {
        payment.Metadata = new(payment.Metadata) { [StatusKey] = status };
        if (error == null) payment.Metadata.Remove(ErrorKey);
        else payment.Metadata[ErrorKey] = error;
    }
}
