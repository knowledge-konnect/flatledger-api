namespace SocietyLedger.Application.DTOs.Society
{
    /// <summary>The admin's own password, so an unlocked phone is not enough to delete a society.</summary>
    public record RequestDeletionRequest(string? Password);
}
