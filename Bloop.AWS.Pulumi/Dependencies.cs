using Pulumi;

namespace Bloop.AWS.Deploy;

internal static class Dependencies
{
    // The caller's options, all of them kept, with further resources that must exist first.
    public static CustomResourceOptions After(CustomResourceOptions? options, params Resource[] resources) =>
        CustomResourceOptions.Merge(options, new CustomResourceOptions { DependsOn = resources });
}
