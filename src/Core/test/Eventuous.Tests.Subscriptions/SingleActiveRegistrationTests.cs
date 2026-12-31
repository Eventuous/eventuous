// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.SingleActive;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class SingleActiveRegistrationTests {
    [Test]
    public async Task Embedded_subscription_gets_no_own_hosted_service_and_group_gets_one() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        var hostedServices = services.Where(d => d.ServiceType == typeof(IHostedService)).ToArray();
        hostedServices.Length.ShouldBe(1);

        await using var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().ToArray();
        hosted.Length.ShouldBe(1);
        hosted[0].ShouldBeOfType<SingleActiveHostedService>().GroupName.ShouldBe("group");
    }

    [Test]
    public async Task Top_level_subscription_keeps_its_own_hosted_service_alongside_a_group() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("gated", _ => { }));
        services.AddSubscription<TestSub, TestOptions>("always-on", _ => { });

        await using var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().ToArray();

        hosted.Length.ShouldBe(2);
        hosted.Count(h => h is SingleActiveHostedService).ShouldBe(1);
        hosted.Count(h => h is SubscriptionHostedService).ShouldBe(1);

        sp.GetServices<TestSub>().Count().ShouldBe(2);
    }

    [Test]
    public async Task Grouped_measured_subscription_reports_the_stream_tail_only_while_active() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions("group", ap => ap.AddSubscription<MeasuredTestSub, TestOptions>("sub1", _ => { }));

        await using var sp = services.BuildServiceProvider();
        var group   = sp.GetRequiredKeyedService<SingleActiveGroup>("group");
        var measure = sp.GetServices<GetSubscriptionEndOfStream>().Single();

        (await measure(CancellationToken.None)).ShouldBe(default(EndOfStream));

        group.MarkActive();

        var active = await measure(CancellationToken.None);
        active.SubscriptionId.ShouldBe("sub1");
        active.Position.ShouldBe(42UL);

        group.MarkInactive();

        (await measure(CancellationToken.None)).ShouldBe(default(EndOfStream));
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
    public async Task Lambda_form_uses_default_group_name() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions(ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        await using var sp = services.BuildServiceProvider();
        sp.GetServices<IHostedService>().Single().ShouldBeOfType<SingleActiveHostedService>()
            .GroupName.ShouldBe(SingleActiveRegistrationExtensions.DefaultGroupName());
    }

    [Test]
    public async Task AddLeaseProvider_registers_global_default_and_UseLeaseProvider_registers_keyed_override() {
        var services = new ServiceCollection();

        services.AddLeaseProvider(_ => new NoOpLeaseProvider());
        services.AddSingleActiveSubscriptions("group", ap => {
            ap.UseLeaseProvider(_ => new NoOpLeaseProvider());
            ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { });
        });

        await using var sp = services.BuildServiceProvider();
        sp.GetService<ILeaseProvider>().ShouldNotBeNull();
        sp.GetKeyedService<ILeaseProvider>("group").ShouldNotBeNull();
    }

    [Test]
    public void Registering_two_groups_with_the_same_name_throws() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        var ex = Should.Throw<InvalidOperationException>(
            () => services.AddSingleActiveSubscriptions("group", ap => ap.AddSubscription<TestSub, TestOptions>("sub2", _ => { }))
        );

        ex.Message.ShouldContain("'group'");
        ex.Message.ShouldContain("AddSingleActiveSubscriptions(groupName, configure)");

        services.Count(d => d.ServiceType == typeof(IHostedService)).ShouldBe(1);

        var defaults = new ServiceCollection();
        defaults.AddSingleActiveSubscriptions(ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));

        Should.Throw<InvalidOperationException>(
            () => defaults.AddSingleActiveSubscriptions(ap => ap.AddSubscription<TestSub, TestOptions>("sub2", _ => { }))
        );
    }

    [Test]
    public void Null_services_throws_argument_null_exception() {
        IServiceCollection services = null!;

        Should.Throw<ArgumentNullException>(() => services.AddSingleActiveSubscriptions("group", _ => { }));
    }

    [Test]
    public async Task Registering_groups_with_different_names_is_allowed() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions("one", ap => ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { }));
        services.AddSingleActiveSubscriptions("two", ap => ap.AddSubscription<TestSub, TestOptions>("sub2", _ => { }));

        await using var sp = services.BuildServiceProvider();
        var groups = sp.GetServices<IHostedService>().OfType<SingleActiveHostedService>().Select(h => h.GroupName).ToArray();

        groups.ShouldBe(["one", "two"], ignoreOrder: true);
    }

    [Test]
    public async Task Options_are_shared_process_wide() {
        var services = new ServiceCollection();

        services.Configure<SingleActiveOptions>(o => o.LeaseDuration = TimeSpan.FromSeconds(42));
        services.AddSingleActiveSubscriptions("group", ap => {
            ap.AddSubscription<TestSub, TestOptions>("sub1", _ => { });
        });

        await using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<SingleActiveOptions>>().Value;
        options.LeaseDuration.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Test]
    [Arguments("inherited", 7)]
    [Arguments("overridden", 3)]
    [Arguments("top-level", 11)]
    public async Task MaxConsecutiveFailures_defaults_only_for_groups_and_can_be_overridden(string subscriptionId, int expected) {
        var services = new ServiceCollection();
        services.Configure<SingleActiveOptions>(o => o.MaxConsecutiveFailures = 7);
        services.AddSingleActiveSubscriptions("group", ap => {
            ap.AddSubscription<TestSub, TestOptions>("inherited", _ => { });
            ap.AddSubscription<TestSub, TestOptions>("overridden", b => b.Configure(o => o.MaxConsecutiveFailures = 3));
        });
        services.AddSubscription<TestSub, TestOptions>("top-level", b => b.Configure(o => o.MaxConsecutiveFailures = 11));

        await using var sp = services.BuildServiceProvider();
        var subscription = sp.GetServices<TestSub>().Single(s => s.SubscriptionId == subscriptionId);

        subscription.MaxConsecutiveFailures.ShouldBe(expected);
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
