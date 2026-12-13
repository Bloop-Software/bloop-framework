using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// ExistingMonitorArn is for an account that already has a monitor of its services, of
// which AWS allows one: the alert is then attached to that one.
public sealed record AlertsArgs(
    string Prefix, string Email, int CostAnomalyThresholdUsd = 10, string? ExistingCostMonitorArn = null);

public sealed record AlertsResult(Aws.Sns.Topic Topic, Output<string> CostMonitorArn);

// A metric of one resource, read as Statistic over Period seconds and compared with Threshold.
public sealed record AlarmArgs(
    string Name,
    string Description,
    string Namespace,
    string MetricName,
    string ComparisonOperator,
    double Threshold,
    IReadOnlyDictionary<string, Input<string>>? Dimensions = null,
    string Statistic = "Average",
    int PeriodSeconds = 300,
    int EvaluationPeriods = 1);

// Where a stack sends word that something needs a person: one address, told of alarms and
// of spending that AWS finds out of the ordinary.
public static class Alerts
{
    // The address is sent a message to confirm before it is told anything. Cost anomalies
    // are mailed by AWS directly, as a daily summary of those whose total reaches the
    // threshold.
    public static AlertsResult Create(AlertsArgs args, CustomResourceOptions? options = null)
    {
        var topic = new Aws.Sns.Topic("alerts", new Aws.Sns.TopicArgs { Name = $"{args.Prefix}-alerts" }, options);

        new Aws.Sns.TopicSubscription("alerts-email", new Aws.Sns.TopicSubscriptionArgs
        {
            Topic = topic.Arn,
            Protocol = "email",
            Endpoint = args.Email,
        }, options);

        var monitorArn = args.ExistingCostMonitorArn is { Length: > 0 } existing
            ? Output.Create(existing)
            : new Aws.CostExplorer.AnomalyMonitor("cost-monitor", new Aws.CostExplorer.AnomalyMonitorArgs
            {
                Name = $"{args.Prefix}-services",
                MonitorType = "DIMENSIONAL",
                MonitorDimension = "SERVICE",
            }, options).Arn;

        new Aws.CostExplorer.AnomalySubscription("cost-alerts", new Aws.CostExplorer.AnomalySubscriptionArgs
        {
            Name = $"{args.Prefix}-cost-alerts",
            Frequency = "DAILY",
            MonitorArnLists = { monitorArn },
            Subscribers =
            {
                new Aws.CostExplorer.Inputs.AnomalySubscriptionSubscriberArgs { Type = "EMAIL", Address = args.Email },
            },
            ThresholdExpression = new Aws.CostExplorer.Inputs.AnomalySubscriptionThresholdExpressionArgs
            {
                Dimension = new Aws.CostExplorer.Inputs.AnomalySubscriptionThresholdExpressionDimensionArgs
                {
                    Key = "ANOMALY_TOTAL_IMPACT_ABSOLUTE",
                    MatchOptions = { "GREATER_THAN_OR_EQUAL" },
                    Values = { args.CostAnomalyThresholdUsd.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                },
            },
        }, options);

        return new AlertsResult(topic, monitorArn);
    }

    // Tells the topic when the alarm goes off and when it clears. A metric with nothing to
    // report, such as a bounce rate when no mail was sent, counts as fine.
    public static Aws.CloudWatch.MetricAlarm Alarm(
        string prefix, Input<string> topicArn, AlarmArgs args, CustomResourceOptions? options = null)
    {
        var alarmArgs = new Aws.CloudWatch.MetricAlarmArgs
        {
            Name = $"{prefix}-{args.Name}",
            AlarmDescription = args.Description,
            Namespace = args.Namespace,
            MetricName = args.MetricName,
            Statistic = args.Statistic,
            Period = args.PeriodSeconds,
            EvaluationPeriods = args.EvaluationPeriods,
            ComparisonOperator = args.ComparisonOperator,
            Threshold = args.Threshold,
            TreatMissingData = "notBreaching",
            AlarmActions = { topicArn },
            OkActions = { topicArn },
        };

        foreach (var (name, value) in args.Dimensions ?? new Dictionary<string, Input<string>>())
            alarmArgs.Dimensions[name] = value;

        return new Aws.CloudWatch.MetricAlarm($"{args.Name}-alarm", alarmArgs, options);
    }
}
