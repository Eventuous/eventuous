// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Leasing;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class ActivePassiveRegistrationTests {
    [Test]
    public async Task Embedded_subscription_gets_no_own_hosted_service_and_group_gets_one() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        var hostedServices = services.Where(d => d.ServiceType == typeof(IHostedService)).ToArray();
        hostedServices.Length.ShouldBe(1);

        await using var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().ToArray();
        hosted.Length.ShouldBe(1);
        hosted[0].ShouldBeOfType<ActivePassiveHostedService>().GroupName.ShouldBe("group");
    }

    [Test]
    public async Task Top_level_subscription_keeps_its_own_hosted_service_alongside_a_group() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("gated", _ => { }));
        services.AddSubscription<TestSub, TestOptions>("always-on", _ => { });

        await using var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().ToArray();

        hosted.Length.ShouldBe(2);
        hosted.Count(h => h is ActivePassiveHostedService).ShouldBe(1);
        hosted.Count(h => h is SubscriptionHostedService).ShouldBe(1);

        // Both subscriptions are still resolvable as concrete singletons.
        sp.GetServices<TestSub>().Count().ShouldBe(2);
    }

    [Test]
    public async Task Grouped_measured_subscription_reports_invalid_while_the_group_is_standby() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions("group", ap => ap.AddSubscription<MeasuredTestSub, TestOptions>("sub1", _ => { }));

        await using var sp = services.BuildServiceProvider();
        var measure = sp.GetServices<GetSubscriptionEndOfStream>().Single();

        var endOfStream = await measure(CancellationToken.None);

        endOfStream.ShouldBe(EndOfStream.Invalid);
    }

    [Test]
    public async Task Grouped_measured_subscription_reports_the_stream_tail_only_while_active() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions("group", ap => ap.AddSubscription<MeasuredTestSub, TestOptions>("sub1", _ => { }));

        await using var sp = services.BuildServiceProvider();
        var group   = sp.GetRequiredKeyedService<ActivePassiveGroup>("group");
        var measure = sp.GetServices<GetSubscriptionEndOfStream>().Single();

        group.MarkActive();

        var active = await measure(CancellationToken.None);
        active.SubscriptionId.ShouldBe("sub1");
        active.Position.ShouldBe(42UL);

        group.MarkInactive();

        var standby = await measure(CancellationToken.None);
        standby.ShouldBe(EndOfStream.Invalid);
    }

    [Test]
    public async Task Top_level_measured_subscription_is_not_gated_by_a_group() {
        var services = new ServiceCollection();

        services.AddSubscription<MeasuredTestSub, TestOptions>("sub1", _ => { });

        await using var sp = services.BuildServiceProvider();
        var measure = sp.GetServices<GetSubscriptionEndOfStream>().Single();

        var endOfStream = await measure(CancellationToken.None);
        endOfStream.SubscriptionId.ShouldBe("sub1");
        endOfStream.Position.ShouldBe(42UL);
    }

    [Test]
    public async Task Default_group_name_is_the_entry_assembly_name() {
        ActivePassiveRegistrationExtensions.DefaultGroupName().ShouldBe(
            System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? ActivePassiveRegistrationExtensions.DefaultGroupNameFallback
        );
    }

    [Test]
    public async Task Lambda_form_uses_default_group_name() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions(ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        await using var sp = services.BuildServiceProvider();
        sp.GetServices<IHostedService>().Single().ShouldBeOfType<ActivePassiveHostedService>()
            .GroupName.ShouldBe(ActivePassiveRegistrationExtensions.DefaultGroupName());
    }

    [Test]
    public async Task AddLeaseStore_registers_global_default_and_UseLeaseStore_registers_keyed_override() {
        var services = new ServiceCollection();

        services.AddLeaseStore(_ => new NoOpLeaseStore());
        services.AddActivePassiveSubscriptions("group", ap => {
            ap.UseLeaseStore(_ => new NoOpLeaseStore());
            ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { });
        });

        services.Any(d => d.ServiceType == typeof(ILeaseStore) && d.ServiceKey == null).ShouldBeTrue("global default is unkeyed");
        services.Any(d => d.ServiceType == typeof(ILeaseStore) && Equals(d.ServiceKey, "group")).ShouldBeTrue("per-group override is keyed by group name");

        await using var sp = services.BuildServiceProvider();
        sp.GetService<ILeaseStore>().ShouldNotBeNull();
        sp.GetKeyedService<ILeaseStore>("group").ShouldNotBeNull();
    }

    [Test]
    public void Registering_two_groups_with_the_same_explicit_name_throws() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        var ex = Should.Throw<InvalidOperationException>(
            () => services.AddActivePassiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("sub2", _ => { }))
        );

        ex.Message.ShouldContain("'group'");
        ex.Message.ShouldContain("AddActivePassiveSubscriptions(groupName, configure)");

        // The duplicate registration left no trace: still only one group hosted service.
        services.Count(d => d.ServiceType == typeof(IHostedService)).ShouldBe(1);
    }

    [Test]
    public void Registering_two_groups_with_the_default_name_throws() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions(ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        Should.Throw<InvalidOperationException>(
            () => services.AddActivePassiveSubscriptions(ap => ap.AddSubscription<TestSub, TestOptions>("sub2", _ => { }))
        );
    }

    [Test]
    public void Null_services_throws_argument_null_exception() {
        IServiceCollection services = null!;

        // The services check must run before the group-name uniqueness scan, so the exception names
        // 'services' rather than the 'source' parameter of the Enumerable.Any call inside it.
        var exception = Should.Throw<ArgumentNullException>(() => services.AddActivePassiveSubscriptions("group", _ => { }));

        exception.ParamName.ShouldBe("services");
    }

    [Test]
    public async Task Registering_groups_with_different_names_is_allowed() {
        var services = new ServiceCollection();

        services.AddActivePassiveSubscriptions("one", ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));
        services.AddActivePassiveSubscriptions("two", ap => ap.AddSubscription<TestSub, TestOptions>("sub2", _ => { }));

        await using var sp = services.BuildServiceProvider();
        var groups = sp.GetServices<IHostedService>().OfType<ActivePassiveHostedService>().Select(h => h.GroupName).ToArray();

        groups.ShouldBe(["one", "two"], ignoreOrder: true);
    }

    [Test]
    public async Task Options_are_shared_process_wide() {
        var services = new ServiceCollection();

        services.Configure<ActivePassiveOptions>(o => o.LeaseDuration = TimeSpan.FromSeconds(42));
        services.AddActivePassiveSubscriptions("group", ap => {
            ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { });
        });

        await using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ActivePassiveOptions>>().Value;
        options.LeaseDuration.ShouldBe(TimeSpan.FromSeconds(42));
        options.RenewInterval.ShouldBe(TimeSpan.FromSeconds(5));
        options.RetryInterval.ShouldBe(TimeSpan.FromSeconds(2));
    }

    record TestOptions : SubscriptionOptions;

    class TestSub(TestOptions options, ConsumePipe consumePipe)
        : EventSubscription<TestOptions>(options, consumePipe, NullLoggerFactory.Instance, null) {
        protected override ValueTask Connect(SubscriptionRun run) => default;
    }

    class MeasuredTestSub(TestOptions options, ConsumePipe consumePipe)
        : EventSubscription<TestOptions>(options, consumePipe, NullLoggerFactory.Instance, null), IMeasuredSubscription {
        protected override ValueTask Connect(SubscriptionRun run) => default;

        public GetSubscriptionEndOfStream GetMeasure() => _ => new(new EndOfStream(SubscriptionId, 42, DateTime.UtcNow));
    }
}
