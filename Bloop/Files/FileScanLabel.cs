namespace Bloop.Files;

public enum FileScanVerdict
{
    // Not labelled yet: the scan has not been through the file.
    Pending,
    Clean,
    Harmful,

    // Labelled as something the scan could not make out.
    Unchecked,
}

// The label whatever scans a file store leaves on each file, read from the file's
// labels (IFileStore.TagsAsync). The defaults are what GuardDuty Malware Protection for
// S3 writes.
public sealed record FileScanLabel(
    string Tag = "GuardDutyMalwareScanStatus",
    string CleanValue = "NO_THREATS_FOUND",
    string ThreatValue = "THREATS_FOUND")
{
    public bool IsValid => Tag.Length > 0 && CleanValue.Length > 0 && ThreatValue.Length > 0;

    public FileScanVerdict Read(IReadOnlyDictionary<string, string> tags) =>
        !tags.TryGetValue(Tag, out var value) ? FileScanVerdict.Pending
        : value == CleanValue ? FileScanVerdict.Clean
        : value == ThreatValue ? FileScanVerdict.Harmful
        : FileScanVerdict.Unchecked;
}
