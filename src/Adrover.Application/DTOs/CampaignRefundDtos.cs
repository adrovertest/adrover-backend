namespace Adrover.Application.DTOs.Advertisement;

public sealed class CampaignRefundDto
{
    public Guid PaymentRecordId { get; set; }
    public string? RefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "INR";
    public string PaymentMethod { get; set; } = string.Empty;
    public string Status { get; set; } = "NotRequested";
    public string? Error { get; set; }
}

public sealed class CampaignRefundSummaryDto
{
    public Guid AdvertisementId { get; set; }
    public string AdvertisementStatus { get; set; } = string.Empty;
    public List<CampaignRefundDto> Refunds { get; set; } = new();
}
