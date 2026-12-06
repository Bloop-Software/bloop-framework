using Pulumi;
using Hubs = Pulumi.AzureNative.NotificationHubs;
using Resources = Pulumi.AzureNative.Resources;

namespace Bloop.Azure.Deploy;

// A notification hub, in a resource group made beforehand. The group decides where the
// hub runs, and lets whoever deploys be given rights over that group alone. The
// namespace name is part of a public address, so it has to be unique across Azure.
// Protect guards the namespace and hub against deletion: a new hub has none of the
// devices or platform credentials the old one held.
public sealed record PushHubArgs(
    string ResourceGroupName,
    Input<string> NamespaceName,
    string HubName,
    string Tier = "Free",
    bool Protect = true,
    string Name = "push");

// ConnectionString is a secret that lets its holder register devices and push to them,
// but not change the hub.
public sealed record PushHubResult(
    Hubs.Namespace Namespace,
    Hubs.NotificationHub Hub,
    Hubs.NotificationHubAuthorizationRule Rule,
    Output<string> ConnectionString);

public static class PushHubs
{
    public const string RuleName = "backend";

    public static readonly IReadOnlyList<string> Tiers = ["Free", "Basic", "Standard"];

    public static PushHubResult Create(PushHubArgs args)
    {
        if (!Tiers.Contains(args.Tier))
            throw new ArgumentException($"A notification hub's tier is one of {string.Join(", ", Tiers)}, not '{args.Tier}'", nameof(args));

        var location = Resources.GetResourceGroup.Invoke(new Resources.GetResourceGroupInvokeArgs
        {
            ResourceGroupName = args.ResourceGroupName,
        }).Apply(group => group.Location);
        var options = new CustomResourceOptions { Protect = args.Protect };

        var space = new Hubs.Namespace($"{args.Name}-namespace", new Hubs.NamespaceArgs
        {
            ResourceGroupName = args.ResourceGroupName,
            NamespaceName = args.NamespaceName,
            Location = location,
            NamespaceType = Hubs.NamespaceType.NotificationHub,
            Sku = new Hubs.Inputs.SkuArgs { Name = args.Tier },
        }, options);

        // Each platform's credentials come from its own developer account and are put on
        // the hub by hand, so none are given here. Keep these inputs as they are: an
        // update sends the hub to Azure again without the credentials, which may clear them.
        var hub = new Hubs.NotificationHub($"{args.Name}-hub", new Hubs.NotificationHubArgs
        {
            ResourceGroupName = args.ResourceGroupName,
            NamespaceName = space.Name,
            NotificationHubName = args.HubName,
            Location = location,
        }, options);

        var rule = new Hubs.NotificationHubAuthorizationRule($"{args.Name}-rule", new Hubs.NotificationHubAuthorizationRuleArgs
        {
            ResourceGroupName = args.ResourceGroupName,
            NamespaceName = space.Name,
            NotificationHubName = hub.Name,
            AuthorizationRuleName = RuleName,
            Rights = { Hubs.AccessRights.Listen, Hubs.AccessRights.Send },
        });

        var keys = Hubs.ListNotificationHubKeys.Invoke(new Hubs.ListNotificationHubKeysInvokeArgs
        {
            ResourceGroupName = args.ResourceGroupName,
            NamespaceName = space.Name,
            NotificationHubName = hub.Name,
            AuthorizationRuleName = rule.Name,
        });

        return new PushHubResult(space, hub, rule, Output.CreateSecret(keys.Apply(k => k.PrimaryConnectionString)));
    }
}
