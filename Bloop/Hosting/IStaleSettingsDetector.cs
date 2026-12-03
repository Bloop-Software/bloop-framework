namespace Bloop.Hosting;

// Recognises a failure that means the settings the process read when it started are no
// longer current, such as a database refusing a password that has been rotated since.
// A host that builds its own services from those settings reads them again.
public interface IStaleSettingsDetector
{
    bool IndicatesStaleSettings(Exception exception);
}
