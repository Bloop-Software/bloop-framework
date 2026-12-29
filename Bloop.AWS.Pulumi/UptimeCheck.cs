using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// Host and Path name the address asked, over HTTPS. A checker counts the address as down
// after FailureThreshold requests in a row that fail, and the address is down once most
// checkers say so. Email is told after DownForMinutes of that, and again when it is back.
public sealed record UptimeCheckArgs(
    string Prefix,
    string Name,
    string Host,
    string Path,
    string Email,
    int IntervalSeconds = 30,
    int FailureThreshold = 3,
    int DownForMinutes = 3);

public sealed record UptimeCheckResult(Aws.Route53.HealthCheck Check, Aws.Sns.Topic Topic, Aws.CloudWatch.MetricAlarm Alarm);

// Asks an address from outside whether it answers, and tells someone when it stops.
public static class UptimeCheck
{
    // Route 53 reports what its checkers find in this region only, and an alarm can only
    // tell a topic of its own region. So the alarm and its topic live here, whatever
    // region the stack is in, and the address is asked to confirm this topic as well.
    public const string MetricRegion = "us-east-1";

    // The fewest Route 53 allows. Each sends its own requests, so more regions are more
    // requests to answer and to log.
    public static readonly IReadOnlyList<string> CheckerRegions = ["eu-west-1", "us-east-1", "ap-southeast-1"];

    // The address must answer 2xx or 3xx within two seconds of the connection, so a
    // function that has to start first can fail a request. The failure threshold and the
    // share of checkers that must agree are what keep that from counting as down.
    public static UptimeCheckResult Create(UptimeCheckArgs args, CustomResourceOptions? options = null)
    {
        var check = new Aws.Route53.HealthCheck($"{args.Name}-uptime", new Aws.Route53.HealthCheckArgs
        {
            Type = "HTTPS",
            Fqdn = args.Host,
            Port = 443,
            ResourcePath = args.Path,
            RequestInterval = args.IntervalSeconds,
            FailureThreshold = args.FailureThreshold,
            Regions = CheckerRegions.ToList(),
            Tags = { ["Name"] = $"{args.Prefix}-{args.Name}" },
        }, options);

        var topic = new Aws.Sns.Topic($"{args.Name}-uptime-alerts", new Aws.Sns.TopicArgs
        {
            Name = $"{args.Prefix}-{args.Name}-uptime",
            Region = MetricRegion,
        }, options);

        new Aws.Sns.TopicSubscription($"{args.Name}-uptime-alerts-email", new Aws.Sns.TopicSubscriptionArgs
        {
            Topic = topic.Arn,
            Protocol = "email",
            Endpoint = args.Email,
            Region = MetricRegion,
        }, options);

        // A check that reports nothing has stopped checking, which is not the same as fine.
        var alarm = new Aws.CloudWatch.MetricAlarm($"{args.Name}-uptime-alarm", new Aws.CloudWatch.MetricAlarmArgs
        {
            Name = $"{args.Prefix}-{args.Name}-down",
            AlarmDescription = $"https://{args.Host}{args.Path} has not answered Route 53's checkers for {args.DownForMinutes} minutes.",
            Namespace = "AWS/Route53",
            MetricName = "HealthCheckStatus",
            Dimensions = { ["HealthCheckId"] = check.Id },
            Statistic = "Minimum",
            Period = 60,
            EvaluationPeriods = args.DownForMinutes,
            ComparisonOperator = "LessThanThreshold",
            Threshold = 1,
            TreatMissingData = "breaching",
            AlarmActions = { topic.Arn },
            OkActions = { topic.Arn },
            Region = MetricRegion,
        }, options);

        return new UptimeCheckResult(check, topic, alarm);
    }
}
