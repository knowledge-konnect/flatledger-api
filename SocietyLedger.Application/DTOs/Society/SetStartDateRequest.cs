namespace SocietyLedger.Application.DTOs.Society
{
    /// <summary>The date from which the society keeps its accounts in FlatLedger.</summary>
    public record SetStartDateRequest(DateOnly StartDate);
}
