namespace Ticketing.Infrastructure.Core.Storage;

/// <summary>
/// Metadata của đối tượng đang lưu trên S3/R2.
/// </summary>
public sealed record StoredObjectMetadata(long ContentLength, string? ContentType);

/// <summary>
/// Trừu tượng hóa dịch vụ lưu trữ file (S3-compatible: MinIO, Cloudflare R2, AWS S3).
/// Dùng chung cho toàn bộ các module (Events ảnh bìa, Ticketing QR vé, Identity avatar...).
/// </summary>
public interface IFileStorage
{
    /// <summary>
    /// Tạo Presigned PUT URL để client upload trực tiếp lên cloud storage.
    /// </summary>
    Task<string> GeneratePresignedPutUrlAsync(
        string objectKey,
        string contentType,
        int expiresInMinutes = 15,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tạo Presigned GET URL để client tải hoặc xem file private.
    /// </summary>
    Task<string> GeneratePresignedGetUrlAsync(
        string objectKey,
        int expiresInMinutes = 60,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Trả về URL công khai (CDN/Custom Domain) nếu cấu hình PublicUrl,
    /// ngược lại trả về null để caller fallback sang Presigned GET URL.
    /// </summary>
    string? GetPublicUrl(string objectKey) => null;

    /// <summary>
    /// Lấy metadata (kích thước, Content-Type) của đối tượng để xác thực sau khi upload.
    /// Trả về null nếu đối tượng không tồn tại.
    /// </summary>
    Task<StoredObjectMetadata?> GetObjectMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Xóa một đối tượng khỏi kho lưu trữ.
    /// </summary>
    Task DeleteObjectAsync(
        string objectKey,
        CancellationToken cancellationToken = default);
}
