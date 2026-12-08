using Adrover.Application.DTOs;
using Adrover.Application.DTOs.Advertisement;
using Adrover.Application.Exceptions;
using Adrover.Domain.Entities;
using Adrover.Data.Repositories;
using Adrover.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Adrover.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Application.Services;

/// <summary>
/// Service for managing advertisement campaigns
/// </summary>
public class AdvertisementService : IAdvertisementService
{
    private readonly IRepository<Advertisement> _advertisementRepository;
    private readonly IRepository<AdPlay> _adPlayRepository;
    private readonly IRepository<User> _userRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly ILogger<AdvertisementService> _logger;
    private readonly AdRoverDbContext _db;
    private readonly CampaignRefundService _refunds;

    private const long MaxVideoFileSize = 100 * 1024 * 1024; // 100MB
    private const long MaxImageFileSize = 10 * 1024 * 1024; // 10MB
    private const int MaxNameLength = 200;
    private const int MaxDescriptionLength = 2000;

    public AdvertisementService(
        IRepository<Advertisement> advertisementRepository,
        IRepository<AdPlay> adPlayRepository,
        IRepository<User> userRepository,
        IFileStorageService fileStorageService,
        ILogger<AdvertisementService> logger,
        AdRoverDbContext db,
        CampaignRefundService refunds)
    {
        _db = db;
        _refunds = refunds;
        _advertisementRepository = advertisementRepository;
        _adPlayRepository = adPlayRepository;
        _userRepository = userRepository;
        _fileStorageService = fileStorageService;
        _logger = logger;
    }

    public async Task<AdvertisementDto> GetAdvertisementAsync(Guid id)
    {
        var ad = await _advertisementRepository.GetByIdAsync(id);
        if (ad == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        return MapToAdvertisementDto(ad);
    }

    public async Task<AdvertisementListResponse> GetClientAdvertisementsAsync(Guid clientId, int pageNumber = 1, int pageSize = 10)
    {
        if (pageNumber < 1 || pageSize < 1 || pageSize > 100 || (long)(pageNumber - 1) * pageSize > int.MaxValue)
            throw new Application.Exceptions.ValidationException("Invalid pagination parameters");

        var advertisements = await _advertisementRepository.FindAsync(ad => ad.ClientId == clientId);
        var orderedAds = advertisements.OrderByDescending(a => a.SubmittedAt).ToList();
        
        var total = orderedAds.Count;
        var skip = (pageNumber - 1) * pageSize;
        var pagedItems = orderedAds.Skip(skip).Take(pageSize).ToList();

        var items = pagedItems.Select(MapToAdvertisementDto).ToList();

        return new AdvertisementListResponse
        {
            Total = total,
            Skip = skip,
            Take = pageSize,
            Items = items
        };
    }

    public async Task<AdvertisementListResponse> GetPendingApprovalsAsync(int pageNumber = 1, int pageSize = 10)
    {
        if (pageNumber < 1 || pageSize < 1 || pageSize > 100)
            throw new Application.Exceptions.ValidationException("Invalid pagination parameters");

        var advertisements = await _advertisementRepository.FindAsync(ad => ad.Status == AdvertisementStatus.PendingApproval);
        var orderedAds = advertisements.OrderBy(a => a.SubmittedAt).ToList();
        
        var total = orderedAds.Count;
        var skip = (pageNumber - 1) * pageSize;
        var pagedItems = orderedAds.Skip(skip).Take(pageSize).ToList();

        var items = pagedItems.Select(MapToAdvertisementDto).ToList();

        return new AdvertisementListResponse
        {
            Total = total,
            Skip = skip,
            Take = pageSize,
            Items = items
        };
    }

    public async Task<AdvertisementDto> CreateAdvertisementAsync(Guid clientId, CreateAdvertisementRequest request)
    {
        var client = await _userRepository.GetByIdAsync(clientId);
        if (client == null)
            throw new NotFoundException("Client user not found");

        if (client.Role != UserRole.Client)
            throw new AuthorizationException("Only clients can create advertisements");

        var advertisement = new Advertisement
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            Name = request.Name,
            Brand = request.Brand,
            Description = request.Description,
            TargetArea = request.TargetArea,
            VideoDurationSeconds = request.VideoDurationSeconds,
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            TargetPlays = request.TargetPlays,
            AssignedCabs = request.AssignedCabs,
            ApprovalAmount = request.ApprovalAmount,
            Status = AdvertisementStatus.PendingApproval,
            SubmittedAt = DateTime.UtcNow,
            ActualPlays = 0,
            PaidAmount = 0
        };

        await _advertisementRepository.AddAsync(advertisement);

        _logger.LogInformation("Advertisement created: {AdvertisementId} by client {ClientId}", advertisement.Id, clientId);

        return MapToAdvertisementDto(advertisement);
    }

    public async Task<AdvertisementDto> UpdateAdvertisementAsync(Guid id, Guid clientId, UpdateAdvertisementRequest request)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(id);
        var advertisement = await _advertisementRepository.GetByIdAsync(id);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        if (advertisement.ClientId != clientId)
            throw new AuthorizationException("You can only update your own advertisements");

        CampaignSetup.EnsureNotStarted(advertisement);
        if (advertisement.RegistrationProgress != null)
            throw new Application.Exceptions.ValidationException("Registration campaigns must be edited through their draft setup before checkout.");
        if (advertisement.Status != AdvertisementStatus.PendingApproval)
            throw new Application.Exceptions.ValidationException("Can only update advertisements in pending approval status");
        if (await _db.Payments.AnyAsync(p => p.AdvertisementId == id))
            throw new Application.Exceptions.ValidationException("Campaign settings are locked after checkout starts.");

        advertisement.Name = request.Name;
        advertisement.Brand = request.Brand;
        advertisement.Description = request.Description;
        advertisement.TargetArea = request.TargetArea;
        advertisement.VideoDurationSeconds = request.VideoDurationSeconds;
        advertisement.StartDate = request.StartDate;
        advertisement.EndDate = request.EndDate;
        advertisement.TargetPlays = request.TargetPlays;
        advertisement.AssignedCabs = request.AssignedCabs;
        advertisement.ApprovalAmount = request.ApprovalAmount;
        advertisement.UpdatedAt = DateTime.UtcNow;

        await _advertisementRepository.UpdateAsync(advertisement);
        await transaction.CommitAsync();

        _logger.LogInformation("Advertisement updated: {AdvertisementId}", id);

        return MapToAdvertisementDto(advertisement);
    }

    public async Task DeleteAdvertisementAsync(Guid id, Guid clientId)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(id);
        var advertisement = await _advertisementRepository.GetByIdAsync(id);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        if (advertisement.ClientId != clientId)
            throw new AuthorizationException("You can only delete your own advertisements");

        CampaignSetup.EnsureNotStarted(advertisement);
        if (advertisement.Status != AdvertisementStatus.PendingApproval && advertisement.Status != AdvertisementStatus.Rejected)
            throw new Application.Exceptions.ValidationException("Can only delete advertisements in pending or rejected status");
        if (await _db.Payments.AnyAsync(p => p.AdvertisementId == id))
            throw new Application.Exceptions.ValidationException("Campaigns cannot be deleted after checkout starts. Contact support.");

        await _advertisementRepository.DeleteAsync(advertisement);
        await transaction.CommitAsync();

        _logger.LogInformation("Advertisement deleted: {AdvertisementId}", id);
    }

    public async Task<AdvertisementDto> SubmitForApprovalAsync(Guid id, Guid clientId)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(id);
        var advertisement = await _advertisementRepository.GetByIdAsync(id);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        if (advertisement.ClientId != clientId)
            throw new AuthorizationException("You can only submit your own advertisements");

        if (advertisement.Status != AdvertisementStatus.PendingApproval)
            throw new Application.Exceptions.ValidationException("Advertisement is not in pending status");

        if (string.IsNullOrEmpty(advertisement.VideoUrl) && string.IsNullOrEmpty(advertisement.ImageUrl))
            throw new Application.Exceptions.ValidationException("Advertisement must have at least one video or image");

        advertisement.Status = AdvertisementStatus.Approved;
        advertisement.UpdatedAt = DateTime.UtcNow;

        await _advertisementRepository.UpdateAsync(advertisement);
        await transaction.CommitAsync();

        _logger.LogInformation("Advertisement submitted for approval: {AdvertisementId}", id);

        return MapToAdvertisementDto(advertisement);
    }

    public async Task<AdvertisementDto> ApproveAdvertisementAsync(Guid id, string adminName)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(id);
        var advertisement = await _advertisementRepository.GetByIdAsync(id);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        if (advertisement.Status != AdvertisementStatus.Approved)
            throw new Application.Exceptions.ValidationException("Only approved advertisements can be activated");
        if (await _db.Payments.AnyAsync(p => p.AdvertisementId == id &&
            p.PaymentMethod == "Cash" && p.Status == PaymentStatus.Refunded))
            throw new Application.Exceptions.ValidationException("A campaign with a refunded cash payment cannot be activated.");

        advertisement.Status = AdvertisementStatus.Active;
        advertisement.ApprovedBy = adminName;
        advertisement.ApprovedAt = DateTime.UtcNow;
        advertisement.UpdatedAt = DateTime.UtcNow;

        await _advertisementRepository.UpdateAsync(advertisement);
        await transaction.CommitAsync();

        _logger.LogInformation("Advertisement approved: {AdvertisementId} by {AdminName}", id, adminName);

        return MapToAdvertisementDto(advertisement);
    }

    public async Task<AdvertisementDto> RejectAdvertisementAsync(Guid id, string rejectionReason, string adminName)
    {
        if (string.IsNullOrWhiteSpace(rejectionReason) || rejectionReason.Trim().Length > 1000)
            throw new Application.Exceptions.ValidationException("Provide a rejection reason of at most 1000 characters.");
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(id);
        var advertisement = await _advertisementRepository.GetByIdAsync(id);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        CampaignSetup.EnsureNotStarted(advertisement);
        if (advertisement.Status is not (AdvertisementStatus.PendingApproval or AdvertisementStatus.Approved or AdvertisementStatus.Rejected))
            throw new Application.Exceptions.ValidationException("Only pending or approved campaigns that have not started can be rejected.");
        if (await _db.AdScreenAllocations.AnyAsync(a => a.AdvertisementId == id
            && (a.Status == "Sent" || a.Status == "Submitting" || a.Status == "Unconfirmed")))
            throw new Application.Exceptions.ValidationException("This campaign has external schedules. Reconcile or remove them before rejection and refund.");
        if (await _db.Payments.AnyAsync(p => p.AdvertisementId == id &&
            p.PaymentMethod == "Cash" && p.Status == PaymentStatus.Completed))
            throw new Application.Exceptions.ValidationException("Return the cash and record the manual refund before rejecting this campaign.");
        if (advertisement.Status == AdvertisementStatus.Rejected
            && advertisement.RejectionReason != rejectionReason.Trim())
            throw new Application.Exceptions.ValidationException("Use the original rejection reason when retrying its refund.");
        var accountedFor = await _db.Payments.Where(p => p.AdvertisementId == id
            && (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.Refunded))
            .SumAsync(p => p.Amount);
        if (advertisement.PaidAmount > accountedFor)
            throw new Application.Exceptions.ValidationException("The paid amount has no matching captured payment record. Reconcile payment before rejection and refund.");

        advertisement.Status = AdvertisementStatus.Rejected;
        advertisement.RejectionReason = rejectionReason.Trim();
        advertisement.ApprovedBy = adminName;
        advertisement.RejectedAt ??= DateTime.UtcNow;
        advertisement.ReadyForScheduling = false;
        advertisement.UpdatedAt = DateTime.UtcNow;

        await _advertisementRepository.UpdateAsync(advertisement);
        await transaction.CommitAsync();
        await transaction.DisposeAsync();
        await _refunds.SubmitAsync(id);

        _logger.LogInformation("Advertisement rejected: {AdvertisementId} by {AdminName}", id, adminName);

        return MapToAdvertisementDto(advertisement);
    }

    public async Task<AdvertisementAnalyticsDto> GetAnalyticsAsync(Guid id)
    {
        var advertisement = await _advertisementRepository.GetByIdAsync(id);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {id} not found");

        var adPlays = await _adPlayRepository.FindAsync(ap => ap.AdvertisementId == id);
        var actualPlays = adPlays.Count();

        var daysActive = advertisement.Status == AdvertisementStatus.Active
            ? (DateTime.UtcNow - advertisement.StartDate).Days
            : (advertisement.EndDate - advertisement.StartDate).Days;

        daysActive = Math.Max(1, daysActive);

        var playPercentage = advertisement.TargetPlays > 0
            ? (decimal)actualPlays / advertisement.TargetPlays * 100
            : 0;

        var averagePlaysPerDay = (decimal)actualPlays / daysActive;

        return new AdvertisementAnalyticsDto
        {
            AdvertisementId = advertisement.Id,
            Name = advertisement.Name,
            TargetPlays = advertisement.TargetPlays,
            ActualPlays = actualPlays,
            PlayPercentage = playPercentage,
            ApprovalAmount = advertisement.ApprovalAmount,
            PaidAmount = advertisement.PaidAmount,
            Status = advertisement.Status.ToString(),
            StartDate = advertisement.StartDate,
            EndDate = advertisement.EndDate,
            DaysActive = daysActive,
            AveragePlaysPerDay = averagePlaysPerDay
        };
    }

    public async Task<FileUploadResponse> UploadVideoAsync(Guid advertisementId, Guid clientId, Stream fileStream, string fileName)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(advertisementId);
        var advertisement = await _advertisementRepository.GetByIdAsync(advertisementId);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {advertisementId} not found");

        if (advertisement.ClientId != clientId)
            throw new AuthorizationException("You can only upload videos for your own advertisements");

        CampaignSetup.EnsureNotStarted(advertisement);
        await EnsureUploadAllowed(advertisement);
        if (!string.IsNullOrEmpty(advertisement.VideoUrl) && advertisement.ContentState != "NotSubmitted")
            throw new Application.Exceptions.ValidationException("The video cannot be replaced after content processing has started.");
        if (fileStream.Length > MaxVideoFileSize)
            throw new Application.Exceptions.ValidationException($"Video file size must not exceed {MaxVideoFileSize / (1024 * 1024)}MB");

        var allowedExtensions = new[] { ".mp4", ".mov" };
        var fileExtension = Path.GetExtension(fileName).ToLower();
        if (!allowedExtensions.Contains(fileExtension))
            throw new Application.Exceptions.ValidationException($"Video file type not allowed. Allowed types: {string.Join(", ", allowedExtensions)}");

        var blobFileName = $"ads/{advertisementId}/video_{DateTime.UtcNow:yyyyMMddHHmmss}{fileExtension}";

        var fileUrl = await _fileStorageService.UploadFileAsync("advertisements", blobFileName, fileStream);
        advertisement.VideoUrl = fileUrl;
        advertisement.UpdatedAt = DateTime.UtcNow;
        var payment = await _db.Payments.SingleOrDefaultAsync(p => p.Id == advertisement.PaymentId);
        await ContentProcessingQueue.EnqueueIfReadyAsync(_db, advertisement, payment);
        await _advertisementRepository.UpdateAsync(advertisement);
        await transaction.CommitAsync();

        _logger.LogInformation("Video uploaded for advertisement: {AdvertisementId}", advertisementId);

        return new FileUploadResponse
        {
            Url = fileUrl,
            FileSize = fileStream.Length,
            UploadedAt = DateTime.UtcNow
        };
    }

    public async Task<FileUploadResponse> UploadImageAsync(Guid advertisementId, Guid clientId, Stream fileStream, string fileName)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockAdvertisement(advertisementId);
        var advertisement = await _advertisementRepository.GetByIdAsync(advertisementId);
        if (advertisement == null)
            throw new NotFoundException($"Advertisement with ID {advertisementId} not found");

        if (advertisement.ClientId != clientId)
            throw new AuthorizationException("You can only upload images for your own advertisements");

        CampaignSetup.EnsureNotStarted(advertisement);
        await EnsureUploadAllowed(advertisement);
        if (fileStream.Length > MaxImageFileSize)
            throw new Application.Exceptions.ValidationException($"Image file size must not exceed {MaxImageFileSize / (1024 * 1024)}MB");

        var allowedExtensions = new[] { ".jpg", ".jpeg", ".png", ".webp" };
        var fileExtension = Path.GetExtension(fileName).ToLower();
        if (!allowedExtensions.Contains(fileExtension))
            throw new Application.Exceptions.ValidationException($"Image file type not allowed. Allowed types: {string.Join(", ", allowedExtensions)}");

        var blobFileName = $"ads/{advertisementId}/image_{DateTime.UtcNow:yyyyMMddHHmmss}{fileExtension}";

        var fileUrl = await _fileStorageService.UploadFileAsync("advertisements", blobFileName, fileStream);
        advertisement.ImageUrl = fileUrl;
        advertisement.UpdatedAt = DateTime.UtcNow;
        await _advertisementRepository.UpdateAsync(advertisement);
        await transaction.CommitAsync();

        _logger.LogInformation("Image uploaded for advertisement: {AdvertisementId}", advertisementId);

        return new FileUploadResponse
        {
            Url = fileUrl,
            FileSize = fileStream.Length,
            UploadedAt = DateTime.UtcNow
        };
    }

    private async Task LockAdvertisement(Guid id)
    {
        await _db.Advertisements.FromSqlInterpolated(
            $"SELECT * FROM [Advertisements] WITH (UPDLOCK) WHERE [Id] = {id}").LoadAsync();
    }

    private async Task EnsureUploadAllowed(Advertisement ad)
    {
        if (ad.RegistrationProgress != null && await _db.Payments.AnyAsync(p => p.AdvertisementId == ad.Id))
            throw new Application.Exceptions.ValidationException("Creative uploads are locked after checkout starts.");
    }

    private static AdvertisementDto MapToAdvertisementDto(Advertisement ad)
    {
        return new AdvertisementDto
        {
            Id = ad.Id,
            ClientId = ad.ClientId,
            Name = ad.Name,
            Brand = ad.Brand,
            Description = ad.Description,
            TargetArea = ad.TargetArea,
            VideoUrl = ad.VideoUrl,
            ImageUrl = ad.ImageUrl,
            VideoDurationSeconds = ad.VideoDurationSeconds,
            StartDate = ad.StartDate,
            EndDate = ad.EndDate,
            TargetPlays = ad.TargetPlays,
            ActualPlays = ad.ActualPlays,
            AssignedCabs = ad.AssignedCabs,
            Status = ad.Status.ToString(),
            ContentId = ad.ContentId,
            ContentState = ad.ContentState,
            ReadyForScheduling = ad.ReadyForScheduling,
            FirstPlayedAt = ad.FirstPlayedAt,
            FirstPlaybackDate = ad.FirstPlaybackDate,
            LastReportedDay = ad.LastReportedDay,
            IsEditable = !CampaignSetup.HasStarted(ad) && ad.PaidAmount == 0 &&
                (ad.Status is AdvertisementStatus.Draft or AdvertisementStatus.PendingApproval),
            SetupValidationMessage = CampaignSetup.GetValidationMessage(ad, DateTimeOffset.UtcNow),
            ApprovalAmount = ad.ApprovalAmount,
            PaidAmount = ad.PaidAmount,
            RejectionReason = ad.RejectionReason,
            ApprovedBy = ad.ApprovedBy,
            ApprovedAt = ad.ApprovedAt,
            RejectedAt = ad.RejectedAt,
            SubmittedAt = ad.SubmittedAt,
            UpdatedAt = ad.UpdatedAt
        };
    }
}
