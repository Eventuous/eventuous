// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Eventuous.Spyglass.Aspire;

[PublicAPI]
public static class SpyglassResourceBuilderExtensions {
    /// <summary>Adds Spyglass Local to the dashboard in run mode only.</summary>
    /// <param name="builder">The Aspire AppHost builder.</param>
    /// <param name="name">The resource name.</param>
    /// <param name="projectPath">
    /// Path to the Local project, absolute or relative to the AppHost directory.
    /// Omit to run the installed <c>eventuous-spyglass</c> tool from PATH.
    /// </param>
    public static IResourceBuilder<SpyglassResource> AddSpyglass(
        this IDistributedApplicationBuilder builder,
        string                              name        = "spyglass",
        string?                             projectPath = null
    ) {
        var command  = projectPath is null ? "eventuous-spyglass" : "dotnet";
        var resource = new SpyglassResource(name, command, builder.AppHostDirectory);

        // Keep the fluent API usable during publish without registering a deployable resource.
        if (!builder.ExecutionContext.IsRunMode) return builder.CreateResourceBuilder(resource);

        if (projectPath is not null) ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);

        var spyglass  = builder.AddResource(resource).WithHttpEndpoint(isProxied: true);
        var port      = spyglass.GetEndpoint("http").Property(EndpointProperty.TargetPort);
        var listenUrl = ReferenceExpression.Create($"http://localhost:{port}");

        if (projectPath is not null) {
            // Load development static web assets without letting a launch profile replace Aspire's listener.
            spyglass.WithArgs("run", "--project", Path.GetFullPath(projectPath, builder.AppHostDirectory), "--no-launch-profile")
                .WithEnvironment("DOTNET_ENVIRONMENT", "Development");
        }

        return spyglass
            .WithEnvironment(ctx => ctx.EnvironmentVariables["ASPNETCORE_URLS"] = listenUrl)
            .WithUrlForEndpoint("http", url => url.DisplayText = "Spyglass");
    }

    /// <summary>Adds a service to the Spyglass selector in registration order.</summary>
    /// <param name="builder">The Spyglass resource.</param>
    /// <param name="service">The service exposing the Spyglass API.</param>
    /// <param name="apiKey">An optional Aspire parameter created with <c>secret: true</c>.</param>
    /// <param name="endpointName">The name of the service's HTTP or HTTPS endpoint.</param>
    public static IResourceBuilder<SpyglassResource> WithService(
        this IResourceBuilder<SpyglassResource>  builder,
        IResourceBuilder<IResourceWithEndpoints> service,
        IResourceBuilder<ParameterResource>?     apiKey       = null,
        string                                   endpointName = "http"
    ) {
        if (!builder.ApplicationBuilder.ExecutionContext.IsRunMode) return builder;

        if (apiKey is { Resource.Secret: false }) throw new ArgumentException("The Spyglass API key must be a secret parameter.", nameof(apiKey));

        var endpoint = service.GetEndpoint(endpointName);
        var prefix   = $"Spyglass__Services__{builder.Resource.ServiceCount++}__";

        builder.WithEnvironment(prefix + "Name", service.Resource.Name)
            .WithEnvironment(prefix + "Url", endpoint);

        if (apiKey is not null) builder.WithEnvironment(prefix + "ApiKey", apiKey);

        return builder;
    }
}
