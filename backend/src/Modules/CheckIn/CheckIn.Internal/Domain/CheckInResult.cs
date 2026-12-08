namespace CheckIn.Internal.Domain;

internal static class CheckInResult
{
    public const string Valid = nameof(Valid);
    public const string AlreadyUsed = nameof(AlreadyUsed);
    public const string Invalid = nameof(Invalid);
    public const string Cancelled = nameof(Cancelled);
}

