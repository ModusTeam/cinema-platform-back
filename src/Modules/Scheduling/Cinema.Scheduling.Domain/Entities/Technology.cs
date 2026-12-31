using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public static class TechnologyTypes
{
    public const string VideoFormat = "VIDEO_FORMAT";
    public const string Projection = "PROJECTION";
    public const string Audio = "AUDIO";

    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        VideoFormat,
        Projection,
        Audio
    };

    public static string Normalize(string type)
    {
        var trimmed = type?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, VideoFormat, StringComparison.OrdinalIgnoreCase)) return VideoFormat;
        if (string.Equals(trimmed, Projection, StringComparison.OrdinalIgnoreCase)) return Projection;
        if (string.Equals(trimmed, Audio, StringComparison.OrdinalIgnoreCase)) return Audio;
        return trimmed;
    }
}

public class Technology
{
    public EntityId<Technology> Id { get; }
    public string Name { get; private set; }
    public string Type { get; private set; }

    public bool IsVideoFormat => string.Equals(Type, TechnologyTypes.VideoFormat, StringComparison.OrdinalIgnoreCase);

    private Technology(
        EntityId<Technology> id,
        string name,
        string type)
    {
        Id = id;
        Name = name;
        Type = type;
    }

    public static Technology New(EntityId<Technology> id, string name, string type)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Technology name is required.");
        if (string.IsNullOrWhiteSpace(type))
            throw new DomainException("Technology type is required.");
        return new(id, name.Trim(), TechnologyTypes.Normalize(type));
    }
}