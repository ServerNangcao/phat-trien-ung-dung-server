using Events.Internal.Infrastructure;
using Events.Internal.Infrastructure.Caching;
using Events.Internal.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Ticketing.SharedKernel;

namespace Events.Internal.Features.Storage;

internal static class CoverImagePolicy
{
    public const long MaxCoverImageBytes = 5 * 1024 * 1024;

    public static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/png",
        "image/webp"
    };
}

/// <summary>
/// Handler tạo Presigned URL để client upload ảnh bìa trực tiếp lên Cloudflare R2 / MinIO.
/// Flow:
///   1. Client gọi API → nhận presigned PUT URL + object key
///   2. Client PUT file thẳng lên R2 (không qua server)
///   3. Client gọi API xác nhận → server lưu object key vào Event.CoverImageKey
/// </summary>
internal sealed class GetUploadPresignedUrlHandler(
    EventsDbContext db,
    IR2StorageService storageService)
{
    public async Task<Result<PresignedUploadResponse>> HandleAsync(
        Guid eventId,
        Guid organizerId,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        if (!CoverImagePolicy.AllowedContentTypes.Contains(contentType))
            return Result.Validation<PresignedUploadResponse>(
                $"Content-Type không hợp lệ. Chỉ chấp nhận: {string.Join(", ", CoverImagePolicy.AllowedContentTypes)}.");

        var @event = await db.Events
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (@event is null)
            return Result.NotFound<PresignedUploadResponse>("Sự kiện không tồn tại.");

        if (@event.OrganizerId != organizerId)
            return Result.Forbidden<PresignedUploadResponse>("Bạn không có quyền upload ảnh cho sự kiện này.");

        // Tạo object key theo cấu trúc: events/{eventId}/cover.{ext}
        var extension = contentType.ToLowerInvariant() switch
        {
            "image/jpeg" => "jpg",
            "image/png" => "png",
            "image/webp" => "webp",
            _ => "jpg"
        };
        var objectKey = $"events/{eventId}/cover.{extension}";

        var presignedUrl = await storageService.GeneratePresignedPutUrlAsync(
            objectKey,
            contentType,
            expiresInMinutes: 15,
            cancellationToken);

        return Result.Success(new PresignedUploadResponse(
            UploadUrl: presignedUrl,
            ObjectKey: objectKey,
            ExpiresInMinutes: 15));
    }
}

/// <summary>
/// Handler xác nhận upload thành công — xác thực ObjectKey theo whitelist, kiểm tra dung lượng/type trên R2, lưu key và xóa cache.
/// </summary>
internal sealed class ConfirmCoverImageUploadHandler(
    EventsDbContext db,
    IEventsCacheService? cache = null,
    IR2StorageService? storageService = null)
{
    internal const long MaxCoverImageBytes = CoverImagePolicy.MaxCoverImageBytes;

    public async Task<Result> HandleAsync(
        Guid eventId,
        Guid organizerId,
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
            return Result.Validation("ObjectKey không được để trống.");

        var normalizedKey = objectKey.Trim();
        if (normalizedKey.Contains("..", StringComparison.Ordinal) ||
            normalizedKey.Contains('\\', StringComparison.Ordinal))
        {
            return Result.Validation("ObjectKey không hợp lệ.");
        }

        var expectedKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            $"events/{eventId}/cover.jpg",
            $"events/{eventId}/cover.png",
            $"events/{eventId}/cover.webp"
        };

        if (!expectedKeys.Contains(normalizedKey))
            return Result.Validation("ObjectKey không đúng định dạng cho sự kiện này.");

        var @event = await db.Events
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (@event is null)
            return Result.NotFound("Sự kiện không tồn tại.");

        if (@event.OrganizerId != organizerId)
            return Result.Forbidden("Bạn không có quyền cập nhật ảnh cho sự kiện này.");

        if (storageService is not null)
        {
            var metadata = await storageService.GetObjectMetadataAsync(normalizedKey, cancellationToken);
            if (metadata is null)
            {
                return Result.Validation("Không tìm thấy tệp ảnh bìa đã tải lên.");
            }

            if (metadata.ContentLength <= 0 || metadata.ContentLength > MaxCoverImageBytes)
            {
                await storageService.DeleteObjectAsync(normalizedKey, cancellationToken);
                return Result.Validation("Dung lượng ảnh bìa không hợp lệ hoặc vượt quá 5 MB.");
            }

            if (!string.IsNullOrWhiteSpace(metadata.ContentType) &&
                !CoverImagePolicy.AllowedContentTypes.Contains(metadata.ContentType))
            {
                await storageService.DeleteObjectAsync(normalizedKey, cancellationToken);
                return Result.Validation("Định dạng ảnh bìa không được hỗ trợ.");
            }
        }

        @event.SetCoverImage(normalizedKey);
        await db.SaveChangesAsync(cancellationToken);

        if (cache is not null)
            await cache.InvalidateEventAsync(@event.Id, @event.Slug, cancellationToken);

        return Result.Success();
    }
}

internal sealed record PresignedUploadResponse(
    string UploadUrl,
    string ObjectKey,
    int ExpiresInMinutes);
