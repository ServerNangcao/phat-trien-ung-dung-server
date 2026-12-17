namespace Ticketing.SharedKernel;

/// <summary>
/// Các vai trò chuẩn trong hệ thống Ticketing.
/// </summary>
public static class AppRoles
{
    public const string Customer = "Customer";
    public const string Staff = "Staff";
    public const string Organizer = "Organizer";
    public const string Admin = "Admin";

    public static readonly IReadOnlyList<string> All = [Customer, Staff, Organizer, Admin];
}
