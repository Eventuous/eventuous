// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Eventuous.Spyglass.Aspire;

namespace Eventuous.Tests.Spyglass.Aspire;

public class SpyglassResourceTests {
    [Test]
    public async Task Installed_tool_receives_only_selected_services_in_registration_order() {
        var builder  = CreateBuilder();
        var payments = builder.AddExecutable("payments", "dotnet", ".").WithHttpsEndpoint(name: "api");
        var bookings = builder.AddExecutable("bookings", "dotnet", ".").WithHttpEndpoint();
        var key      = builder.AddParameter("payments-key", "test-key", secret: true);
        builder.AddExecutable("unselected", "dotnet", ".").WithHttpEndpoint();

        var spyglass = builder.AddSpyglass()
            .WithService(bookings)
            .WithService(payments, apiKey: key, endpointName: "api");

        Allocate(bookings.GetEndpoint("http"), 5101);
        Allocate(payments.GetEndpoint("api"), 5102);
        Allocate(spyglass.GetEndpoint("http"), 5103, "6103");

        var environment = await spyglass.Resource.GetEnvironmentVariableValuesAsync();

        await Assert.That(builder.Resources.OfType<SpyglassResource>().Single()).IsSameReferenceAs(spyglass.Resource);
        await Assert.That(spyglass.Resource.Command).IsEqualTo("eventuous-spyglass");
        await Assert.That(await spyglass.Resource.GetArgumentValuesAsync()).IsEmpty();
        await Assert.That(environment["Spyglass__Services__0__Name"]).IsEqualTo("bookings");
        await Assert.That(environment["Spyglass__Services__0__Url"]).IsEqualTo("http://localhost:5101");
        await Assert.That(environment["Spyglass__Services__1__Name"]).IsEqualTo("payments");
        await Assert.That(environment["Spyglass__Services__1__Url"]).IsEqualTo("https://localhost:5102");
        await Assert.That(environment["Spyglass__Services__1__ApiKey"]).IsEqualTo("test-key");
        await Assert.That(environment.ContainsKey("Spyglass__Services__0__ApiKey")).IsFalse();
        await Assert.That(environment.Keys.Where(k => k.StartsWith("Spyglass__Services__2__"))).IsEmpty();
        await Assert.That(await bookings.Resource.GetEnvironmentVariableValuesAsync()).IsEmpty();
        await Assert.That(await payments.Resource.GetEnvironmentVariableValuesAsync()).IsEmpty();
    }

    [Test]
    public async Task Source_launch_keeps_the_key_off_the_command_line_and_dashboard_link() {
        var builder  = CreateBuilder();
        var service  = builder.AddExecutable("bookings", "dotnet", ".").WithHttpEndpoint();
        var key      = builder.AddParameter("bookings-key", "test-key", secret: true);
        var project  = Path.Combine("local tools", "Eventuous.Spyglass.Local.csproj");
        var spyglass = builder.AddSpyglass(projectPath: project).WithService(service, key);
        var endpoint = spyglass.GetEndpoint("http");

        Allocate(service.GetEndpoint("http"), 5101);
        Allocate(endpoint, 5103, "6103");

        var environment = await spyglass.Resource.GetEnvironmentVariableValuesAsync();
        var arguments   = await spyglass.Resource.GetArgumentValuesAsync();
        var urls        = new ResourceUrlsCallbackContext(
            builder.ExecutionContext, spyglass.Resource, [new() { Endpoint = endpoint, Url = endpoint.Url }], CancellationToken.None
        );

        foreach (var callback in spyglass.Resource.Annotations.OfType<ResourceUrlsCallbackAnnotation>()) await callback.Callback(urls);

        await Assert.That(spyglass.Resource.Command).IsEqualTo("dotnet");
        await Assert.That(arguments).IsEquivalentTo(["run", "--project", Path.GetFullPath(project, builder.AppHostDirectory), "--no-launch-profile"]);
        await Assert.That(environment["DOTNET_ENVIRONMENT"]).IsEqualTo("Development");
        await Assert.That(environment["Spyglass__Services__0__ApiKey"]).IsEqualTo("test-key");
        await Assert.That(environment["ASPNETCORE_URLS"]).IsEqualTo("http://localhost:6103");
        await Assert.That(endpoint.EndpointAnnotation.IsExternal).IsFalse();
        await Assert.That(urls.Urls.Single().Url).IsEqualTo("http://localhost:5103");
        await Assert.That(urls.Urls.Single().DisplayText).IsEqualTo("Spyglass");
    }

    [Test]
    public async Task Each_service_keeps_its_own_secret_parameter_reference_until_launch() {
        var builder     = CreateBuilder();
        var bookings    = builder.AddExecutable("bookings", "dotnet", ".").WithHttpEndpoint();
        var payments    = builder.AddExecutable("payments", "dotnet", ".").WithHttpEndpoint();
        var bookingsKey = builder.AddParameter("bookings-key", secret: true);
        var paymentsKey = builder.AddParameter("payments-key", secret: true);

        var spyglass = builder.AddSpyglass()
            .WithService(bookings, bookingsKey)
            .WithService(payments, paymentsKey);

        var context = new EnvironmentCallbackContext(builder.ExecutionContext, spyglass.Resource, [], CancellationToken.None);

        foreach (var callback in spyglass.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);

        await Assert.That(context.EnvironmentVariables["Spyglass__Services__0__ApiKey"]).IsSameReferenceAs(bookingsKey.Resource);
        await Assert.That(context.EnvironmentVariables["Spyglass__Services__1__ApiKey"]).IsSameReferenceAs(paymentsKey.Resource);
    }

    [Test]
    public async Task Rejects_an_api_key_from_a_non_secret_parameter() {
        var builder  = CreateBuilder();
        var service  = builder.AddExecutable("bookings", "dotnet", ".").WithHttpEndpoint();
        var key      = builder.AddParameter("bookings-key", "test-key");
        var spyglass = builder.AddSpyglass();

        await Assert.That(() => spyglass.WithService(service, key)).Throws<ArgumentException>();
    }

    [Test]
    public async Task Publish_skips_the_entire_resource() {
        var builder = CreateBuilder("--publisher", "manifest");
        var service = builder.AddExecutable("bookings", "dotnet", ".").WithHttpEndpoint();

        builder.AddSpyglass().WithService(service).WaitFor(service);

        await Assert.That(builder.ExecutionContext.IsPublishMode).IsTrue();
        await Assert.That(builder.Resources.Select(r => r.Name)).IsEquivalentTo(["bookings"]);
        await Assert.That(await service.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish)).IsEmpty();
    }

    static IDistributedApplicationBuilder CreateBuilder(params string[] args)
        => DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });

    static void Allocate(EndpointReference endpoint, int port, string? targetPort = null) {
        var annotation = endpoint.EndpointAnnotation;
        annotation.AllocatedEndpoint = new(annotation, "localhost", port, targetPort);
    }
}
