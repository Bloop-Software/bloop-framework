using Pulumi;
using System.Text.Json;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// UseNatGateway false puts a small instance in its place: a fraction of the cost, at the
// price of patching it and losing outbound access while it restarts. The instance keeps
// the image it was created from until NatImageId names another, which replaces it.
// Either way everything leaves from one address that stays the same until the stack moves
// from one kind of NAT to the other, so a service outside can be told to trust it.
// InterfaceEndpoints are AWS services, such as "secretsmanager", that the functions then
// reach inside the VPC instead of through NAT; each is charged by the hour in every zone.
// FlowLogs keeps a record of every connection in the VPC, accepted or refused, in a
// bucket for FlowLogRetentionDays.
public sealed record NetworkArgs(
    string Prefix, bool UseNatGateway = true, string CidrPrefix = "10.20", string? NatImageId = null,
    IReadOnlyList<string>? InterfaceEndpoints = null, bool FlowLogs = false, int FlowLogRetentionDays = 90);

// OutboundRoute is what gives the private subnets a way out. Anything that calls an AWS
// service or the internet as it starts must wait for it. OutboundAddress is the public
// address everything in the private subnets is seen to come from.
public sealed record NetworkResult(
    Aws.Ec2.Vpc Vpc,
    IReadOnlyList<Aws.Ec2.Subnet> PrivateSubnets,
    Aws.Ec2.SecurityGroup FunctionSecurityGroup,
    Aws.Ec2.SecurityGroup DatabaseSecurityGroup,
    Aws.Ec2.Route OutboundRoute,
    Output<string> OutboundAddress);

// A VPC over two availability zones. Functions and the database live in private subnets
// that nothing on the internet can reach; the functions reach the internet through NAT.
public static class Network
{
    private const string NatImageParameter = "/aws/service/ami-amazon-linux-latest/al2023-ami-kernel-default-arm64";

    private const string AnyAddress = "0.0.0.0/0";

    public static NetworkResult Create(NetworkArgs args, CustomResourceOptions? options = null)
    {
        var zones = Aws.GetAvailabilityZones.Invoke(
            new Aws.GetAvailabilityZonesInvokeArgs { State = "available" },
            new InvokeOptions { Provider = options?.Provider });

        var vpc = new Aws.Ec2.Vpc("vpc", new Aws.Ec2.VpcArgs
        {
            CidrBlock = $"{args.CidrPrefix}.0.0/16",
            EnableDnsHostnames = true,
            EnableDnsSupport = true,
            Tags = Name(args, "vpc"),
        }, options);

        var publicSubnet = new Aws.Ec2.Subnet("public-subnet", new Aws.Ec2.SubnetArgs
        {
            VpcId = vpc.Id,
            CidrBlock = $"{args.CidrPrefix}.0.0/24",
            AvailabilityZone = zones.Apply(z => z.Names[0]),
            Tags = Name(args, "public"),
        }, options);

        var privateSubnets = Enumerable.Range(0, 2)
            .Select(index => new Aws.Ec2.Subnet($"private-subnet-{index}", new Aws.Ec2.SubnetArgs
            {
                VpcId = vpc.Id,
                CidrBlock = $"{args.CidrPrefix}.{10 + index}.0/24",
                AvailabilityZone = zones.Apply(z => z.Names[index]),
                Tags = Name(args, $"private-{index}"),
            }, options))
            .ToList();

        var internetGateway = new Aws.Ec2.InternetGateway("internet-gateway", new Aws.Ec2.InternetGatewayArgs
        {
            VpcId = vpc.Id,
            Tags = Name(args, "internet"),
        }, options);

        var publicRoutes = new Aws.Ec2.RouteTable("public-routes", new Aws.Ec2.RouteTableArgs
        {
            VpcId = vpc.Id,
            Tags = Name(args, "public"),
        }, options);

        var publicRoute = new Aws.Ec2.Route("public-internet-route", new Aws.Ec2.RouteArgs
        {
            RouteTableId = publicRoutes.Id,
            DestinationCidrBlock = AnyAddress,
            GatewayId = internetGateway.Id,
        }, options);

        var publicAssociation = new Aws.Ec2.RouteTableAssociation("public-routes-association", new Aws.Ec2.RouteTableAssociationArgs
        {
            SubnetId = publicSubnet.Id,
            RouteTableId = publicRoutes.Id,
        }, options);

        var privateRoutes = new Aws.Ec2.RouteTable("private-routes", new Aws.Ec2.RouteTableArgs
        {
            VpcId = vpc.Id,
            Tags = Name(args, "private"),
        }, options);

        var (outboundRoute, outboundAddress) = args.UseNatGateway
            ? RouteThroughNatGateway(args, publicSubnet, privateRoutes, internetGateway, options)
            : RouteThroughNatInstance(
                args, vpc, publicSubnet, privateRoutes, [internetGateway, publicRoute, publicAssociation], options);

        for (var index = 0; index < privateSubnets.Count; index++)
        {
            new Aws.Ec2.RouteTableAssociation($"private-routes-association-{index}", new Aws.Ec2.RouteTableAssociationArgs
            {
                SubnetId = privateSubnets[index].Id,
                RouteTableId = privateRoutes.Id,
            }, options);
        }

        var functionSecurityGroup = new Aws.Ec2.SecurityGroup("function-sg", new Aws.Ec2.SecurityGroupArgs
        {
            VpcId = vpc.Id,
            Description = "Lambda functions: outbound only",
            Egress = { AllowAllOutbound() },
            Tags = Name(args, "functions"),
        }, options);

        var databaseSecurityGroup = new Aws.Ec2.SecurityGroup("database-sg", new Aws.Ec2.SecurityGroupArgs
        {
            VpcId = vpc.Id,
            Description = "PostgreSQL, from the functions only",
            Ingress =
            {
                new Aws.Ec2.Inputs.SecurityGroupIngressArgs
                {
                    Protocol = "tcp",
                    FromPort = 5432,
                    ToPort = 5432,
                    SecurityGroups = { functionSecurityGroup.Id },
                },
            },
            Tags = Name(args, "database"),
        }, options);

        if (args.InterfaceEndpoints is { Count: > 0 } services)
            CreateInterfaceEndpoints(args, services, vpc, privateSubnets, functionSecurityGroup, options);

        if (args.FlowLogs)
            CreateFlowLogs(args, vpc, options);

        return new NetworkResult(
            vpc, privateSubnets, functionSecurityGroup, databaseSecurityGroup, outboundRoute, outboundAddress);
    }

    // With its private name on, the service's usual address answers from inside the VPC,
    // so the functions need no telling.
    private static void CreateInterfaceEndpoints(
        NetworkArgs args, IReadOnlyList<string> services, Aws.Ec2.Vpc vpc, IReadOnlyList<Aws.Ec2.Subnet> privateSubnets,
        Aws.Ec2.SecurityGroup functionSecurityGroup, CustomResourceOptions? options)
    {
        var securityGroup = new Aws.Ec2.SecurityGroup("endpoint-sg", new Aws.Ec2.SecurityGroupArgs
        {
            VpcId = vpc.Id,
            Description = "AWS services reached inside the VPC, from the functions only",
            Ingress =
            {
                new Aws.Ec2.Inputs.SecurityGroupIngressArgs
                {
                    Protocol = "tcp",
                    FromPort = 443,
                    ToPort = 443,
                    SecurityGroups = { functionSecurityGroup.Id },
                },
            },
            Tags = Name(args, "endpoints"),
        }, options);

        foreach (var service in services.Distinct(StringComparer.Ordinal))
        {
            new Aws.Ec2.VpcEndpoint($"{service}-endpoint", new Aws.Ec2.VpcEndpointArgs
            {
                VpcId = vpc.Id,
                ServiceName = Output.Format($"com.amazonaws.{vpc.Region}.{service}"),
                VpcEndpointType = "Interface",
                SubnetIds = privateSubnets.Select(subnet => subnet.Id).ToList(),
                SecurityGroupIds = { securityGroup.Id },
                PrivateDnsEnabled = true,
                Tags = Name(args, service),
            }, options);
        }
    }

    // Records go to a bucket rather than a log group: delivering to a bucket needs no role,
    // and the role that deploys may not create one for it.
    private static void CreateFlowLogs(NetworkArgs args, Aws.Ec2.Vpc vpc, CustomResourceOptions? options)
    {
        var bucket = new Aws.S3.Bucket("flow-logs", new Aws.S3.BucketArgs
        {
            BucketPrefix = $"{args.Prefix}-flow-logs-",
            ForceDestroy = true,
        }, options);

        var privateAccess = new Aws.S3.BucketPublicAccessBlock("flow-logs-private", new Aws.S3.BucketPublicAccessBlockArgs
        {
            Bucket = bucket.Id,
            BlockPublicAcls = true,
            BlockPublicPolicy = true,
            IgnorePublicAcls = true,
            RestrictPublicBuckets = true,
        }, options);

        new Aws.S3.BucketLifecycleConfiguration("flow-logs-expiry", new Aws.S3.BucketLifecycleConfigurationArgs
        {
            Bucket = bucket.Id,
            Rules =
            {
                new Aws.S3.Inputs.BucketLifecycleConfigurationRuleArgs
                {
                    Id = "expire",
                    Status = "Enabled",
                    Filter = new Aws.S3.Inputs.BucketLifecycleConfigurationRuleFilterArgs { Prefix = "" },
                    Expiration = new Aws.S3.Inputs.BucketLifecycleConfigurationRuleExpirationArgs { Days = args.FlowLogRetentionDays },
                },
            },
        }, options);

        var policy = new Aws.S3.BucketPolicy("flow-logs-policy", new Aws.S3.BucketPolicyArgs
        {
            Bucket = bucket.Id,
            Policy = Output.Tuple(bucket.Arn, vpc.OwnerId).Apply(t => FlowLogPolicy(t.Item1, t.Item2)),
        }, Dependencies.After(options, privateAccess));

        new Aws.Ec2.FlowLog("flow-log", new Aws.Ec2.FlowLogArgs
        {
            VpcId = vpc.Id,
            TrafficType = "ALL",
            LogDestinationType = "s3",
            LogDestination = bucket.Arn,
            MaxAggregationInterval = 600,
            Tags = Name(args, "flow-log"),
        }, Dependencies.After(options, policy));
    }

    // Only the log delivery service, and only on behalf of this account.
    public static string FlowLogPolicy(string bucketArn, string accountId) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new object[]
        {
            new
            {
                Effect = "Allow",
                Principal = new { Service = "delivery.logs.amazonaws.com" },
                Action = "s3:PutObject",
                Resource = $"{bucketArn}/AWSLogs/{accountId}/*",
                Condition = new
                {
                    StringEquals = new Dictionary<string, string>
                    {
                        ["s3:x-amz-acl"] = "bucket-owner-full-control",
                        ["aws:SourceAccount"] = accountId,
                    },
                },
            },
            new
            {
                Effect = "Allow",
                Principal = new { Service = "delivery.logs.amazonaws.com" },
                Action = "s3:GetBucketAcl",
                Resource = bucketArn,
                Condition = new { StringEquals = new Dictionary<string, string> { ["aws:SourceAccount"] = accountId } },
            },
        },
    });

    private static (Aws.Ec2.Route Route, Output<string> Address) RouteThroughNatGateway(
        NetworkArgs args, Aws.Ec2.Subnet publicSubnet, Aws.Ec2.RouteTable privateRoutes,
        Aws.Ec2.InternetGateway internetGateway, CustomResourceOptions? options)
    {
        var address = new Aws.Ec2.Eip("nat-address", new Aws.Ec2.EipArgs
        {
            Domain = "vpc",
            Tags = Name(args, "nat"),
        }, options);

        var gateway = new Aws.Ec2.NatGateway("nat-gateway", new Aws.Ec2.NatGatewayArgs
        {
            AllocationId = address.Id,
            SubnetId = publicSubnet.Id,
            Tags = Name(args, "nat"),
        }, Dependencies.After(options, internetGateway));

        var route = new Aws.Ec2.Route("private-internet-route", new Aws.Ec2.RouteArgs
        {
            RouteTableId = privateRoutes.Id,
            DestinationCidrBlock = AnyAddress,
            NatGatewayId = gateway.Id,
        }, options);

        return (route, address.PublicIp);
    }

    private static (Aws.Ec2.Route Route, Output<string> Address) RouteThroughNatInstance(
        NetworkArgs args, Aws.Ec2.Vpc vpc, Aws.Ec2.Subnet publicSubnet, Aws.Ec2.RouteTable privateRoutes,
        Resource[] wayOut, CustomResourceOptions? options)
    {
        // The instance installs what it needs from the internet the first time it
        // starts, so its own way out has to be complete before it exists. A new image is
        // published every few weeks. Following it would replace the instance, and cut
        // outbound access, on whichever deployment happened to come next, so the newest
        // image is only what a new instance starts from. In its 512 MB, dnf is killed for
        // lack of memory unless it can swap. What it runs at start only runs on its first
        // start, so a change to that replaces it.
        //
        // Amazon Linux 2023 offers an instance only the packages of the release its image
        // was built from, so that it never changes by itself. This one is told to follow
        // the latest release instead, and installs security updates every day. An update
        // to the kernel or to a library everything uses only takes hold after a restart,
        // which the instance gives itself early on a Sunday when one is needed; its
        // forwarding rules, its swap and its timers all survive that. Forwarding is set up
        // before any of this, so that nothing here can leave the functions without it.
        var instanceOptions = Dependencies.After(options, wayOut);
        if (args.NatImageId == null)
            instanceOptions.IgnoreChanges.Add("ami");

        var securityGroup = new Aws.Ec2.SecurityGroup("nat-sg", new Aws.Ec2.SecurityGroupArgs
        {
            VpcId = vpc.Id,
            Description = "NAT instance: forwards traffic from inside the VPC",
            Ingress =
            {
                new Aws.Ec2.Inputs.SecurityGroupIngressArgs
                {
                    Protocol = "-1",
                    FromPort = 0,
                    ToPort = 0,
                    CidrBlocks = { vpc.CidrBlock },
                },
            },
            Egress = { AllowAllOutbound() },
            Tags = Name(args, "nat"),
        }, options);

        var instance = new Aws.Ec2.Instance("nat-instance", new Aws.Ec2.InstanceArgs
        {
            Ami = args.NatImageId is { } imageId ? imageId : NewestImage(options),
            InstanceType = "t4g.nano",
            SubnetId = publicSubnet.Id,
            VpcSecurityGroupIds = { securityGroup.Id },
            AssociatePublicIpAddress = true,
            SourceDestCheck = false,
            UserDataReplaceOnChange = true,
            UserData = """
                #!/bin/bash
                set -euo pipefail
                dd if=/dev/zero of=/swapfile bs=1M count=1024
                chmod 600 /swapfile
                mkswap /swapfile
                swapon /swapfile
                echo "/swapfile none swap defaults 0 0" >> /etc/fstab
                echo latest > /etc/dnf/vars/releasever
                for attempt in 1 2 3 4 5 6; do
                    dnf install -y iptables-services && break
                    sleep 10
                done
                echo "net.ipv4.ip_forward = 1" > /etc/sysctl.d/90-nat.conf
                sysctl --system
                interface=$(ip route show default | awk '{print $5; exit}')
                iptables -t nat -A POSTROUTING -o "$interface" -j MASQUERADE
                iptables -F FORWARD
                service iptables save
                systemctl enable --now iptables
                dnf install -y dnf-automatic dnf-utils
                sed -i -e 's/^upgrade_type *=.*/upgrade_type = security/' /etc/dnf/automatic.conf
                systemctl enable --now dnf-automatic-install.timer
                cat > /usr/local/sbin/restart-when-needed <<'SCRIPT'
                #!/bin/bash
                needs-restarting -r > /dev/null
                if [ $? -eq 1 ]; then
                    systemctl reboot
                fi
                SCRIPT
                chmod 755 /usr/local/sbin/restart-when-needed
                cat > /etc/systemd/system/restart-when-needed.service <<'UNIT'
                [Unit]
                Description=Restart when an installed update needs it

                [Service]
                Type=oneshot
                ExecStart=/usr/local/sbin/restart-when-needed
                UNIT
                cat > /etc/systemd/system/restart-when-needed.timer <<'UNIT'
                [Unit]
                Description=Weekly check for a needed restart

                [Timer]
                OnCalendar=Sun *-*-* 03:30:00 UTC
                Persistent=true

                [Install]
                WantedBy=timers.target
                UNIT
                systemctl daemon-reload
                systemctl enable --now restart-when-needed.timer
                """,
            MetadataOptions = new Aws.Ec2.Inputs.InstanceMetadataOptionsArgs { HttpTokens = "required" },
            Tags = Name(args, "nat"),
        }, instanceOptions);

        // The address the instance is given as it starts is what it installs through, and
        // would change with every stop or replacement. This one is its own and stays: it
        // takes the place of the first once attached, and moves to the next instance when
        // this one is replaced.
        var address = new Aws.Ec2.Eip("nat-instance-address", new Aws.Ec2.EipArgs
        {
            Domain = "vpc",
            Tags = Name(args, "nat"),
        }, options);

        new Aws.Ec2.EipAssociation("nat-instance-address-association", new Aws.Ec2.EipAssociationArgs
        {
            AllocationId = address.Id,
            InstanceId = instance.Id,
        }, options);

        var route = new Aws.Ec2.Route("private-internet-route", new Aws.Ec2.RouteArgs
        {
            RouteTableId = privateRoutes.Id,
            DestinationCidrBlock = AnyAddress,
            NetworkInterfaceId = instance.PrimaryNetworkInterfaceId,
        }, options);

        return (route, address.PublicIp);
    }

    // The image id is public information that the parameter store happens to mark secret;
    // left secret it would force the whole instance to be treated as one.
    private static Output<string> NewestImage(CustomResourceOptions? options) =>
        Output.Unsecret(Aws.Ssm.GetParameter.Invoke(
            new Aws.Ssm.GetParameterInvokeArgs { Name = NatImageParameter },
            new InvokeOptions { Provider = options?.Provider }).Apply(parameter => parameter.Value));

    private static Aws.Ec2.Inputs.SecurityGroupEgressArgs AllowAllOutbound() => new()
    {
        Protocol = "-1",
        FromPort = 0,
        ToPort = 0,
        CidrBlocks = { AnyAddress },
    };

    private static InputMap<string> Name(NetworkArgs args, string suffix) =>
        new() { ["Name"] = $"{args.Prefix}-{suffix}" };
}
