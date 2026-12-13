using Adrover.Application.DTOs;
using Adrover.Data.Context;
using Adrover.Domain.Exceptions;
using Adrover.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Adrover.Api.Controllers;

[ApiController]
[Route("api/admin/advertisements")]
[Authorize(Policy = "SuperAdminOnly")]
public class AdminCreativeController(AdRoverDbContext db, IFileStorageService storage) : ControllerBase
{
    [HttpGet("{id:guid}/creative")]
    public async Task<IActionResult> Creative(Guid id, CancellationToken cancellationToken)
    {
        var ad = await db.Advertisements.AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new { a.VideoUrl, a.ImageUrl })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ResourceNotFoundException("Campaign not found.");
        Response.Headers.CacheControl = "no-store";
        return Ok(new ApiResponse<object>
        {
            Success = true,
            Data = new { VideoUrl = await PreviewUrl(ad.VideoUrl, id), ImageUrl = await PreviewUrl(ad.ImageUrl, id) }
        });
    }

    private async Task<string?> PreviewUrl(string? value, Guid id)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new BusinessLogicException("This creative cannot be previewed.");
        var prefix = $"/advertisements/ads/{id}/";
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal))
            throw new BusinessLogicException("This creative cannot be previewed.");
        return await storage.GenerateSasUrlAsync("advertisements", path["/advertisements/".Length..], TimeSpan.FromMinutes(15));
    }
}
