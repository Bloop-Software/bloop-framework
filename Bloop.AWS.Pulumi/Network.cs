using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// UseNatGateway false puts a small instance in its place: a fraction of the cost, at the
// price of patching it and losing outbound access while it restarts. The instance keeps
// the image it was created from until NatImageId names another, which replaces it.
public sealed record NetworkArgs(
    string Prefix, bool UseNatGateway = true, string CidrPrefix = "10.20", string? NatImageId = null);

// OutboundRoute is what gives the private subnets a way out. Anything that calls an AWS
// service or the internet as it starts must wait for it.
public sealed record NetworkResult(
    Aws.Ec2.Vpc Vpc,
    IReadOnlyList<Aws.Ec2.Subnet> PrivateSubnets,
    Aws.Ec2.SecurityGroup FunctionSecurityGroup,
    Aws.Ec2.SecurityGroup DatabaseSecurityGroup,
    Aws.Ec2.Route OutboundRoute);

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

        var outboundRoute = args.UseNatGateway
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

        return new NetworkResult(vpc, privateSubnets, functionSecurityGroup, databaseSecurityGroup, outboundRoute);
    }

    private static Aws.Ec2.Route RouteThroughNatGateway(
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
        }, DependsOn(options, [internetGateway]));

        return new Aws.Ec2.Route("private-internet-route", new Aws.Ec2.RouteArgs
        {
            RouteTableId = privateRoutes.Id,
            DestinationCidrBlock = AnyAddress,
            NatGatewayId = gateway.Id,
        }, options);
    }

    private static Aws.Ec2.Route RouteThroughNatInstance(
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
        var instanceOptions = DependsOn(options, wayOut);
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
                """,
            MetadataOptions = new Aws.Ec2.Inputs.InstanceMetadataOptionsArgs { HttpTokens = "required" },
            Tags = Name(args, "nat"),
        }, instanceOptions);

        return new Aws.Ec2.Route("private-internet-route", new Aws.Ec2.RouteArgs
        {
            RouteTableId = privateRoutes.Id,
            DestinationCidrBlock = AnyAddress,
            NetworkInterfaceId = instance.PrimaryNetworkInterfaceId,
        }, options);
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

    private static CustomResourceOptions DependsOn(CustomResourceOptions? options, Resource[] resources) => new()
    {
        Provider = options?.Provider,
        DependsOn = resources,
    };
}
