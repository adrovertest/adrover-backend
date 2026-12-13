namespace Adrover.Domain.Entities;

public class EmailOtp
{
    public string EmailKey { get; set; } = string.Empty;
    public Guid Id { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }
}

public class EmailOtpSend
{
    public Guid Id { get; set; }
    public string EmailKey { get; set; } = string.Empty;
    public string IpKey { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
