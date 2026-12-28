namespace Cinema.Domain.Exceptions;

public class PricingConflictException(string pricingName, string seatType, DateTime sessionStart)
    : DomainException($"Conflicting pricing rules found for pricing '{pricingName}', seat type '{seatType}', start '{sessionStart:O}'.")
{
    public string PricingName { get; } = pricingName;
    public string SeatType { get; } = seatType;
    public DateTime SessionStart { get; } = sessionStart;
}
