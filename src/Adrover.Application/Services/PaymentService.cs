using Adrover.Application.DTOs.Payment;
using Adrover.Application.Exceptions;
using Adrover.Domain.Entities;
using Adrover.Data.Repositories;
using Adrover.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Adrover.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Application.Services;

/// <summary>
/// Service for managing payments and orders
/// </summary>
public class PaymentService : IPaymentService
{
    private readonly IRepository<Payment> _paymentRepository;
    private readonly IRepository<Advertisement> _advertisementRepository;
    private readonly IRepository<User> _userRepository;
    private readonly IRepository<Wallet> _walletRepository;
    private readonly IPaymentGatewayService _paymentGateway;
    private readonly ILogger<PaymentService> _logger;
    private readonly AdRoverDbContext _db;
    private readonly CampaignRefundService _refunds;
    private readonly AdminCampaignPaymentService _adminPayments;

    public PaymentService(
        IRepository<Payment> paymentRepository,
        IRepository<Advertisement> advertisementRepository,
        IRepository<User> userRepository,
        IRepository<Wallet> walletRepository,
        IPaymentGatewayService paymentGateway,
        ILogger<PaymentService> logger,
        AdRoverDbContext db,
        CampaignRefundService refunds,
        AdminCampaignPaymentService adminPayments)
    {
        _db = db;
        _refunds = refunds;
        _adminPayments = adminPayments;
        _paymentRepository = paymentRepository;
        _advertisementRepository = advertisementRepository;
        _userRepository = userRepository;
        _walletRepository = walletRepository;
        _paymentGateway = paymentGateway;
        _logger = logger;
    }

    public async Task<PaymentOrderDto> CreateOrderAsync(Guid userId, CreateOrderRequest request)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockCampaign(request.AdvertisementId);
        var result = await CreateOrderCoreAsync(userId, request);
        await transaction.CommitAsync();
        return result;
    }

    private async Task LockCampaign(Guid id)
    {
        await _db.Advertisements.FromSqlInterpolated(
            $"SELECT * FROM [Advertisements] WITH (UPDLOCK) WHERE [Id] = {id}").LoadAsync();
    }

    private async Task<PaymentOrderDto> CreateOrderCoreAsync(Guid userId, CreateOrderRequest request)
    {
        var user = await _userRepository.GetByIdAsync(userId);
        if (user == null)
            throw new NotFoundException("User not found");

        var advertisement = await _advertisementRepository.GetByIdAsync(request.AdvertisementId);
        if (advertisement == null)
            throw new NotFoundException("Advertisement not found");

        if (advertisement.ClientId != userId)
            throw new AuthorizationException("You can only pay for your own advertisements");
        if (advertisement.Status is AdvertisementStatus.Rejected or AdvertisementStatus.Cancelled)
            throw new Application.Exceptions.ValidationException("This campaign is no longer accepting payments.");

        var existing = (await _paymentRepository.FindAsync(p => p.AdvertisementId == advertisement.Id))
            .OrderByDescending(p => p.CreatedAt).FirstOrDefault();
        if (existing != null)
        {
            if (existing.PaymentLinkId != null || existing.OrderId == $"link_{advertisement.Id:N}")
                throw new Application.Exceptions.ValidationException("This campaign uses a payment link. Use the existing link instead of creating another payment.");
            if (request.Amount != existing.Amount)
                throw new Application.Exceptions.ValidationException("Amount must match the existing order amount");
            if (existing.Status is not (PaymentStatus.Completed or PaymentStatus.Refunded))
                await RefreshPaymentAsync(existing);
            return MapOrder(existing);
        }
        if (advertisement.PaidAmount > 0)
            throw new Application.Exceptions.ValidationException("This campaign already has a payment. Contact support before paying again.");
        if (advertisement.RegistrationProgress != null)
        {
            if (advertisement.Status != AdvertisementStatus.Draft)
                throw new Application.Exceptions.ValidationException("This registration is no longer awaiting checkout.");
            RegistrationDraftWorkflow.PrepareCheckout(advertisement);
            await _advertisementRepository.UpdateAsync(advertisement);
        }

        if (advertisement.ApprovalAmount <= 0)
            throw new Application.Exceptions.ValidationException("The advertisement does not have a payable amount");

        if (request.Amount != advertisement.ApprovalAmount)
            throw new Application.Exceptions.ValidationException("Amount must match the advertisement's approved amount");

        var amountInPaise = advertisement.ApprovalAmount * 100m;
        if (amountInPaise != decimal.Truncate(amountInPaise) || amountInPaise > int.MaxValue)
            throw new Application.Exceptions.ValidationException("Amount must be a valid Razorpay amount in paise");

        var paymentId = Guid.NewGuid();
        var metadata = new Dictionary<string, string>
        {
            { "email", user.Email },
            { "phone", user.Phone },
            { "name", user.FullName },
            { "advertisementId", request.AdvertisementId.ToString() },
            { "paymentId", paymentId.ToString() }
        };
        var razorpayOrder = await _paymentGateway.CreateOrderAsync(
            advertisement.ApprovalAmount,
            "INR",
            $"PAY_{paymentId:N}",
            metadata);

        var payment = new Payment
        {
            Id = paymentId,
            UserId = userId,
            AdvertisementId = request.AdvertisementId,
            OrderId = razorpayOrder.Id,
            Amount = advertisement.ApprovalAmount,
            Currency = "INR",
            Status = PaymentStatus.Pending,
            Description = request.Description,
            CreatedAt = DateTime.UtcNow,
            Metadata = metadata
        };

        await _paymentRepository.AddAsync(payment);

        _logger.LogInformation("Razorpay order created: {OrderId} for user {UserId}", payment.OrderId, userId);

        return MapOrder(payment);
    }

    public async Task<PaymentDto> VerifyPaymentAsync(Guid userId, VerifyPaymentRequest request)
    {
        var campaignId = await _db.Payments.Where(p => p.OrderId == request.OrderId && p.UserId == userId)
            .Select(p => p.AdvertisementId).SingleOrDefaultAsync();
        if (!campaignId.HasValue)
            throw new NotFoundException("Payment order not found");
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockCampaign(campaignId.Value);
        var result = await VerifyPaymentCoreAsync(userId, request);
        await transaction.CommitAsync();
        return result;
    }

    private async Task<PaymentDto> VerifyPaymentCoreAsync(Guid userId, VerifyPaymentRequest request)
    {
        var payment = await _paymentRepository.FirstOrDefaultAsync(p => p.OrderId == request.OrderId);
        if (payment == null)
            throw new NotFoundException("Payment order not found");

        if (payment.UserId != userId)
            throw new AuthorizationException("You can only verify your own payments");

        var isValid = _paymentGateway.VerifyPaymentSignature(
            payment.OrderId,
            request.PaymentId,
            request.Signature);

        if (!isValid)
            throw new Application.Exceptions.ValidationException("Payment signature verification failed");

        if (payment.Status is PaymentStatus.Completed or PaymentStatus.Refunded)
        {
            if (payment.PaymentId != request.PaymentId)
                throw new Application.Exceptions.ValidationException("The order has already been paid by a different payment");
            return MapToPaymentDto(payment);
        }

        var gatewayPayment = await _paymentGateway.GetPaymentDetailsAsync(request.PaymentId);
        if (gatewayPayment.Id != request.PaymentId)
            throw new Application.Exceptions.ValidationException("Payment ID does not match the verification request");

        payment.Signature = request.Signature;
        await SynchronizePaymentAsync(payment, gatewayPayment);
        _logger.LogInformation(
            "Payment status verified: {OrderId}, {PaymentId}, {Status}",
            payment.OrderId,
            request.PaymentId,
            payment.Status);

        return MapToPaymentDto(payment);
    }

    public async Task<PaymentDto> GetPaymentAsync(Guid userId, Guid id)
    {
        var payment = await _paymentRepository.GetByIdAsync(id);
        if (payment == null)
            throw new NotFoundException("Payment not found");

        if (payment.UserId != userId)
            throw new AuthorizationException("You can only view your own payments");

        return MapToPaymentDto(payment);
    }

    public async Task<PaymentDto> GetOrderStatusAsync(Guid userId, string orderId)
    {
        var order = await _db.Payments.Where(p => p.OrderId == orderId)
            .Select(p => new { p.UserId, p.AdvertisementId, p.PaymentLinkId, p.PaymentMethod }).SingleOrDefaultAsync();
        if (order?.AdvertisementId is not Guid campaignId)
            throw new NotFoundException("Payment order not found");
        if (order.UserId != userId)
            throw new AuthorizationException("You can only view your own payments");
        if (order.PaymentLinkId != null)
        {
            await _adminPayments.SynchronizeLinkAsync(campaignId, order.PaymentLinkId);
            var linkPayment = await _db.Payments.SingleAsync(p => p.AdvertisementId == campaignId);
            return MapToPaymentDto(linkPayment);
        }
        if (order.PaymentMethod is "Cash" or "PaymentLink")
        {
            var recordedPayment = await _db.Payments.SingleAsync(p => p.OrderId == orderId);
            return MapToPaymentDto(recordedPayment);
        }

        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockCampaign(campaignId);
        var payment = await _paymentRepository.FirstOrDefaultAsync(p => p.OrderId == orderId)
            ?? throw new NotFoundException("Payment order not found");
        await RefreshPaymentAsync(payment);
        await transaction.CommitAsync();
        return MapToPaymentDto(payment);
    }

    public async Task<PaymentHistoryResponse> GetPaymentHistoryAsync(Guid userId, int pageNumber = 1, int pageSize = 10)
    {
        if (pageNumber < 1 || pageSize < 1 || pageSize > 100)
            throw new Application.Exceptions.ValidationException("Invalid pagination parameters");

        var payments = await _paymentRepository.FindAsync(p => p.UserId == userId);
        var orderedPayments = payments.OrderByDescending(p => p.CreatedAt).ToList();

        var total = orderedPayments.Count;
        var skip = (pageNumber - 1) * pageSize;
        var pagedItems = orderedPayments.Skip(skip).Take(pageSize).ToList();

        var items = pagedItems.Select(MapToPaymentDto).ToList();
        var adIds = items.Where(i => i.AdvertisementId.HasValue).Select(i => i.AdvertisementId!.Value).Distinct().ToList();
        if (adIds.Count > 0)
        {
            var names = (await _advertisementRepository.FindAsync(a => adIds.Contains(a.Id)))
                .ToDictionary(a => a.Id, a => a.Name);
            foreach (var item in items)
                if (item.AdvertisementId is Guid id && names.TryGetValue(id, out var name))
                    item.AdvertisementName = name;
        }

        return new PaymentHistoryResponse
        {
            Total = total,
            Skip = skip,
            Take = pageSize,
            Items = items
        };
    }

    public async Task<PaymentDto?> ProcessWebhookAsync(string jsonPayload, string signature)
    {
        if (!_paymentGateway.VerifyWebhookSignature(jsonPayload, signature))
            throw new Application.Exceptions.ValidationException("Webhook signature verification failed");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(jsonPayload);
        }
        catch (JsonException ex)
        {
            throw new Application.Exceptions.ValidationException($"Invalid webhook payload: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            var eventName = root.GetProperty("event").GetString();
            if (eventName == "payment_link.paid")
            {
                var linkEntity = root.GetProperty("payload").GetProperty("payment_link").GetProperty("entity");
                var linkId = linkEntity.GetProperty("id").GetString();
                var reference = linkEntity.GetProperty("reference_id").GetString();
                if (string.IsNullOrWhiteSpace(linkId) || reference == null ||
                    !reference.StartsWith("link_", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(reference[5..], "N", out var adId))
                    throw new Application.Exceptions.ValidationException("Invalid payment link webhook.");
                await _adminPayments.SynchronizeLinkAsync(adId, linkId);
                return null;
            }
            if (eventName is "refund.created" or "refund.processed" or "refund.failed")
            {
                var refund = root.GetProperty("payload").GetProperty("refund").GetProperty("entity");
                await _refunds.ProcessWebhookAsync(
                    refund.GetProperty("payment_id").GetString() ?? string.Empty,
                    refund.GetProperty("id").GetString() ?? string.Empty);
                return null;
            }
            if (eventName is not ("payment.captured" or "order.paid" or "payment.failed" or "payment.authorized"))
                return null;

            var entity = root.GetProperty("payload").GetProperty("payment").GetProperty("entity");
            var orderId = entity.GetProperty("order_id").GetString();
            if (string.IsNullOrWhiteSpace(orderId))
                throw new Application.Exceptions.ValidationException("Webhook payment has no order ID");

            var campaignId = await _db.Payments.Where(p => p.OrderId == orderId)
                .Select(p => p.AdvertisementId).SingleOrDefaultAsync();
            if (!campaignId.HasValue)
                throw new NotFoundException("Payment order not found");
            await using var transaction = await _db.Database.BeginTransactionAsync();
            await LockCampaign(campaignId.Value);
            var payment = await _paymentRepository.FirstOrDefaultAsync(p => p.OrderId == orderId);
            if (payment == null)
                throw new NotFoundException("Payment order not found");
            if (payment.Status == PaymentStatus.Completed || payment.Status == PaymentStatus.Refunded)
                return MapToPaymentDto(payment);

            var amount = entity.GetProperty("amount").GetInt32();
            var currency = entity.GetProperty("currency").GetString();
            if (amount != decimal.ToInt32(payment.Amount * 100m) ||
                !string.Equals(currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
                throw new Application.Exceptions.ValidationException("Webhook payment details do not match the order");

            await RefreshPaymentAsync(payment);
            await transaction.CommitAsync();
            _logger.LogInformation(
                "Razorpay webhook processed: {OrderId}, event {EventName}",
                payment.OrderId,
                eventName);

            return MapToPaymentDto(payment);
        }
    }

    private async Task RefreshPaymentAsync(Payment payment)
    {
        RazorpayPaymentDetails? gatewayPayment;
        if ((payment.Status is PaymentStatus.Completed or PaymentStatus.Refunded) &&
            !string.IsNullOrEmpty(payment.PaymentId))
        {
            gatewayPayment = await _paymentGateway.GetPaymentDetailsAsync(payment.PaymentId);
            if (gatewayPayment.Id != payment.PaymentId)
                throw new Application.Exceptions.ValidationException("Payment ID does not match the stored payment");
        }
        else
        {
            var attempts = await _paymentGateway.GetOrderPaymentsAsync(payment.OrderId);
            gatewayPayment = attempts.OrderBy(p => p.Status switch
            {
                "captured" => 0,
                "refunded" => 1,
                "authorized" => 2,
                "created" => 3,
                "failed" => 4,
                _ => 5
            }).FirstOrDefault();
        }

        if (gatewayPayment != null)
            await SynchronizePaymentAsync(payment, gatewayPayment);
    }

    private static void ValidatePaymentDetails(Payment payment, RazorpayPaymentDetails gatewayPayment)
    {
        if (string.IsNullOrWhiteSpace(gatewayPayment.Id) ||
            gatewayPayment.OrderId != payment.OrderId ||
            gatewayPayment.Amount != decimal.ToInt32(payment.Amount * 100m) ||
            !string.Equals(gatewayPayment.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
            throw new Application.Exceptions.ValidationException("Payment details do not match the order");
    }

    private async Task SynchronizePaymentAsync(Payment payment, RazorpayPaymentDetails gatewayPayment)
    {
        ValidatePaymentDetails(payment, gatewayPayment);
        var rejectedRefundedPayment = false;
        if (gatewayPayment.Status == "refunded" && payment.AdvertisementId is Guid adId)
        {
            var ad = await _advertisementRepository.GetByIdAsync(adId);
            rejectedRefundedPayment = ad?.Status == AdvertisementStatus.Rejected;
        }
        if (payment.Status == PaymentStatus.Refunded ||
            (payment.Status == PaymentStatus.Completed && gatewayPayment.Status is not ("captured" or "refunded")))
            return;

        if (gatewayPayment.Status == "authorized")
        {
            var captured = await _paymentGateway.CapturePaymentAsync(
                gatewayPayment.Id, decimal.ToInt32(payment.Amount * 100m), payment.Currency);
            if (captured.Id != gatewayPayment.Id)
                throw new Application.Exceptions.ValidationException("Captured payment ID does not match the authorized payment");

            ValidatePaymentDetails(payment, captured);
            gatewayPayment = captured;
        }

        var status = gatewayPayment.Status switch
        {
            "captured" => PaymentStatus.Completed,
            "refunded" when rejectedRefundedPayment => PaymentStatus.Completed,
            "refunded" => PaymentStatus.Refunded,
            "failed" => PaymentStatus.Failed,
            "created" or "authorized" => PaymentStatus.Processing,
            _ => throw new Application.Exceptions.ValidationException($"Unsupported Razorpay payment status: {gatewayPayment.Status}")
        };

        payment.PaymentId = gatewayPayment.Id;
        payment.PaymentMethod = gatewayPayment.Method;
        payment.CardLastFour = gatewayPayment.CardLastFour;
        payment.CardIssuer = gatewayPayment.CardIssuer;
        payment.Status = status;
        if (status == PaymentStatus.Completed)
        {
            payment.ProcessedAt ??= DateTime.UtcNow;
            payment.FailedAt = null;
            await UpdateAdvertisementPaidAmountAsync(payment);
        }
        else if (status == PaymentStatus.Failed)
        {
            payment.FailedAt ??= DateTime.UtcNow;
        }
        else if (status == PaymentStatus.Processing)
        {
            payment.FailedAt = null;
        }

        await _paymentRepository.UpdateAsync(payment);
    }

    private async Task UpdateAdvertisementPaidAmountAsync(Payment payment)
    {
        if (!payment.AdvertisementId.HasValue)
            return;

        var advertisement = await _advertisementRepository.GetByIdAsync(payment.AdvertisementId.Value);
        if (advertisement == null)
            throw new NotFoundException("Advertisement for the payment not found");

        advertisement.PaymentId = payment.Id;
        advertisement.PaidAmount = payment.Amount;
        if (advertisement.Status == AdvertisementStatus.Draft && advertisement.RegistrationProgress != null)
            advertisement.Status = AdvertisementStatus.PendingApproval;
        advertisement.UpdatedAt = DateTime.UtcNow;
        if (advertisement.Status == AdvertisementStatus.Rejected)
        {
            await _advertisementRepository.UpdateAsync(advertisement);
            await _refunds.RefundAsync(advertisement, submit: true);
            return;
        }
        await ContentProcessingQueue.EnqueueIfReadyAsync(_db, advertisement, payment);
        await _advertisementRepository.UpdateAsync(advertisement);
    }

    private PaymentOrderDto MapOrder(Payment payment) => new()
    {
        Id = payment.Id,
        OrderId = payment.OrderId,
        KeyId = _paymentGateway.KeyId,
        Amount = payment.Amount,
        AmountInPaise = decimal.ToInt32(payment.Amount * 100m),
        Currency = payment.Currency,
        Status = (payment.Status == PaymentStatus.Failed ? PaymentStatus.Pending : payment.Status).ToString(),
        CreatedAt = payment.CreatedAt
    };

    private static PaymentDto MapToPaymentDto(Payment payment)
    {
        return new PaymentDto
        {
            Id = payment.Id,
            OrderId = payment.OrderId,
            PaymentId = payment.PaymentId,
            Amount = payment.Amount,
            Currency = payment.Currency,
            Status = payment.Status.ToString(),
            PaymentMethod = payment.PaymentMethod ?? string.Empty,
            CardLastFour = payment.CardLastFour,
            CardIssuer = payment.CardIssuer,
            CreatedAt = payment.CreatedAt,
            ProcessedAt = payment.ProcessedAt,
            AdvertisementId = payment.AdvertisementId
        };
    }
}
