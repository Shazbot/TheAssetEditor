namespace Editors.ImportExport.Exporting.Exporters.RmvToGltf;

/// <summary>A battle-bin slot that can supply a default animation, in anim pack order.</summary>
internal sealed record GltfAnimationDefaultEntry(string SkeletonName, string SlotName, string AnimationFile);

/// <summary>
/// Selects the neutral standing animation from WH3 battle-bin semantics. The
/// slot names are authoritative; animation filenames are only used as the
/// returned reference and are never inspected to choose the slot.
/// </summary>
public sealed class GltfAnimationDefaultResolver : IGltfAnimationDefaultResolver
{
    private static readonly (string IdlePrefix, string StandSlot)[] Stances =
    [
        ("STAND_IDLE_", "STAND"),
        ("RIDER_STAND_IDLE_", "RIDER_STAND"),
        ("FLY_IDLE_", "FLY_STAND"),
        ("RIDER_FLY_IDLE_", "RIDER_FLY_STAND")
    ];

    private readonly GltfAnimationMetadataContextResolver _metadataResolver;

    /// <summary>
    /// The entries come from the metadata index, so the anim packs are parsed
    /// once per loaded pack set and not on every catalog request.
    /// </summary>
    public GltfAnimationDefaultResolver(GltfAnimationMetadataContextResolver metadataResolver)
    {
        _metadataResolver = metadataResolver;
    }

    internal static bool IsDefaultSlot(string slotName)
        => Stances.Any(stance => IsStanceSlot(slotName, stance.IdlePrefix, stance.StandSlot));

    private static bool IsStanceSlot(string slotName, string idlePrefix, string standSlot)
        => slotName.StartsWith(idlePrefix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(slotName, standSlot, StringComparison.OrdinalIgnoreCase);

    public GltfAnimationDefaults? Resolve(string skeletonName, IReadOnlySet<string> availableAnimationPaths)
    {
        var entries = _metadataResolver.GetDefaultEntries(skeletonName);

        var defaults = new GltfAnimationDefaults(
            Select(entries, availableAnimationPaths, Stances[0].IdlePrefix, Stances[0].StandSlot),
            Select(entries, availableAnimationPaths, Stances[1].IdlePrefix, Stances[1].StandSlot),
            Select(entries, availableAnimationPaths, Stances[2].IdlePrefix, Stances[2].StandSlot),
            Select(entries, availableAnimationPaths, Stances[3].IdlePrefix, Stances[3].StandSlot));

        return defaults.Ground == null
            && defaults.Rider == null
            && defaults.Flying == null
            && defaults.RiderFlying == null
            ? null
            : defaults;
    }

    private static GltfAnimationDefault? Select(
        IEnumerable<GltfAnimationDefaultEntry> entries,
        IReadOnlySet<string> availableAnimationPaths,
        string idlePrefix,
        string standSlot)
    {
        var candidates = entries
            .Where(entry => string.IsNullOrWhiteSpace(entry.AnimationFile) == false)
            .Where(entry => availableAnimationPaths.Contains(NormalizePath(entry.AnimationFile)))
            .Where(entry => IsStanceSlot(entry.SlotName, idlePrefix, standSlot))
            .ToList();

        var preferred = candidates
            .Where(entry => string.Equals(entry.SlotName, idlePrefix + "1", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault()
            ?? candidates
                .Where(entry => entry.SlotName.StartsWith(idlePrefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => IdleNumber(entry.SlotName, idlePrefix))
                .FirstOrDefault()
            ?? candidates.FirstOrDefault(entry =>
                string.Equals(entry.SlotName, standSlot, StringComparison.OrdinalIgnoreCase));

        return preferred == null ? null : new GltfAnimationDefault(preferred.AnimationFile, preferred.SlotName);
    }

    private static int IdleNumber(string slotName, string idlePrefix)
        => int.TryParse(slotName[idlePrefix.Length..], out var number) ? number : int.MaxValue;

    private static string NormalizePath(string path) => path.Replace('\\', '/').Trim();
}
