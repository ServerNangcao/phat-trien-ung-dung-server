using Microsoft.Extensions.Logging;

namespace Events.Internal.Infrastructure.Storage;

/// <summary>
/// Giải quyết CoverImageKey thành URL ảnh hoàn chỉnh:
/// giữ nguyên URL tuyệt đối (ảnh seed), ưu tiên PublicUrl (CDN R2), hoặc fallback sang Presigned GET URL.
/// </summary>
internal static class CoverImageUrlResolver
{
    public static async Task<string?> ResolveAsync(
        string? coverImageKey,
        IR2StorageService? storageService,
        ILogger? logger = null,
        Guid? eventId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(coverImageKey))
        {
            return null;
        }

        var trimmed = coverImageKey.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (storageService is null)
        {
            return null;
        }

        var publicUrl = storageService.GetPublicUrl(trimmed);
        if (!string.IsNullOrWhiteSpace(publicUrl))
        {
            return publicUrl;
        }

        try
        {
            return await storageService.GeneratePresignedGetUrlAsync(
                trimmed,
                expiresInMinutes: 60,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Không thể tạo URL ảnh bìa cho sự kiện {EventId}",
                eventId);
            return null;
        }
    }
}
