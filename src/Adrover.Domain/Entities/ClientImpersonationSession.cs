namespace Adrover.Domain.Entities;

public class ClientImpersonationSession
{
    public Guid Id { get; set; }
    public Guid AdminId { get; set; }
    public Guid ClientId { get; set; }
    public string AdminVersion { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? EndedAt { get; set; }
}
