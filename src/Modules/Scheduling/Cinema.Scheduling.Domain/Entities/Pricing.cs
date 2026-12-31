using Cinema.Domain.Common;
using Cinema.Domain.Constants;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public class Pricing
{
    public EntityId<Pricing> Id { get; }
    public string Name { get; private set; }
    public int Version { get; private set; } = 1;
    public EntityId<Pricing>? ParentPricingId { get; private set; }
    public bool IsActive { get; private set; } = true;
    public decimal Format3DSurcharge { get; private set; }
    public decimal PremiereSurcharge { get; private set; }
    public decimal SpecialEventSurcharge { get; private set; }
    public DateTime CreatedAtUtc { get; private set; } = DateTime.UtcNow;

    public ICollection<PricingItem>? PricingItems { get; private set; } = [];

    private Pricing(
        EntityId<Pricing> id,
        string name,
        int version,
        EntityId<Pricing>? parentPricingId,
        bool isActive,
        decimal format3DSurcharge,
        decimal premiereSurcharge,
        decimal specialEventSurcharge,
        DateTime createdAtUtc)
    {
        Id = id;
        Name = name;
        Version = version;
        ParentPricingId = parentPricingId;
        IsActive = isActive;
        Format3DSurcharge = format3DSurcharge;
        PremiereSurcharge = premiereSurcharge;
        SpecialEventSurcharge = specialEventSurcharge;
        CreatedAtUtc = createdAtUtc;
    }

    public static Pricing New(
        EntityId<Pricing> id,
        string name,
        int version = 1,
        decimal format3DSurcharge = 0m,
        decimal premiereSurcharge = 0m,
        decimal specialEventSurcharge = 0m,
        EntityId<Pricing>? parentPricingId = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Pricing name is required.");
        if (version < 1)
            throw new DomainException("Pricing version must be at least 1.");
        if (format3DSurcharge < 0 || premiereSurcharge < 0 || specialEventSurcharge < 0)
            throw new DomainException("Surcharges cannot be negative.");

        return new(id, name.Trim(), version, parentPricingId, true,
            format3DSurcharge, premiereSurcharge, specialEventSurcharge, DateTime.UtcNow);
    }

    public static Pricing CreateHybridS4(
        EntityId<Pricing> id,
        string name,
        decimal format3DSurcharge = S4ReferenceCatalog.Format3DSurcharge,
        decimal premiereSurcharge = S4ReferenceCatalog.PremiereSurcharge,
        decimal specialEventSurcharge = S4ReferenceCatalog.SpecialEventSurcharge)
        => New(id, name, version: 1, format3DSurcharge, premiereSurcharge, specialEventSurcharge);

    public Pricing CreateNextVersion(
        EntityId<Pricing> nextId,
        string? name = null,
        decimal? format3DSurcharge = null,
        decimal? premiereSurcharge = null,
        decimal? specialEventSurcharge = null)
    {
        IsActive = false;
        return New(
            nextId,
            string.IsNullOrWhiteSpace(name) ? Name : name.Trim(),
            Version + 1,
            format3DSurcharge ?? Format3DSurcharge,
            premiereSurcharge ?? PremiereSurcharge,
            specialEventSurcharge ?? SpecialEventSurcharge,
            parentPricingId: Id);
    }

    public void Deactivate() => IsActive = false;
}