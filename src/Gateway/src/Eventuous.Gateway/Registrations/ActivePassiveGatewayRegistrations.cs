// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Gateway;
using Eventuous.Subscriptions.Leasing;
using Eventuous.Subscriptions.Registrations;

// ReSharper disable CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

using Eventuous.Producers;
using Extensions;

/// <summary>
/// Active-passive variants of the gateway registrations: the gateway's subscription is embedded in an
/// <see cref="ActivePassiveBuilder"/> group, so it runs only on the lease holder. The producer is
/// registered ungated — it only produces when the gateway handler runs, which only happens there.
/// </summary>
[PublicAPI]
public static class ActivePassiveGatewayRegistrations {
    extension(ActivePassiveBuilder builder) {
        /// <summary>
        /// Registers a gateway inside an active-passive group, with a producer that has options.
        /// </summary>
        public ActivePassiveBuilder AddGateway<TSubscription, TSubscriptionOptions, TProducer, TProduceOptions>(
                string                                                            subscriptionId,
                RouteAndTransform<TProduceOptions>                                routeAndTransform,
                Action<TSubscriptionOptions>?                                     configureSubscription = null,
                Action<SubscriptionBuilder<TSubscription, TSubscriptionOptions>>? configureBuilder      = null,
                bool                                                              awaitProduce          = true
            )
            where TSubscription : EventSubscription<TSubscriptionOptions>
            where TProducer : class, IProducer<TProduceOptions>
            where TProduceOptions : class
            where TSubscriptionOptions : SubscriptionOptions {
            builder.Services.TryAddSingleton<TProducer>();
            builder.Services.AddHostedServiceIfSupported<TProducer>();

            builder.AddSubscription<TSubscription, TSubscriptionOptions>(
                subscriptionId,
                b => {
                    b.Configure(configureSubscription);
                    configureBuilder?.Invoke(b);

                    b.AddEventHandler(sp => new GatewayHandler<TProduceOptions>(
                            new GatewayProducer<TProduceOptions>(sp.GetRequiredService<TProducer>()),
                            routeAndTransform,
                            awaitProduce
                        )
                    );
                }
            );

            return builder;
        }

        /// <summary>
        /// Registers a gateway inside an active-passive group, expecting the routing and transformation
        /// function to be registered in the service collection as <see cref="RouteAndTransform{TProduceOptions}"/>.
        /// </summary>
        public ActivePassiveBuilder AddGateway<TSubscription, TSubscriptionOptions, TProducer, TProduceOptions>(
                string                                                            subscriptionId,
                Action<TSubscriptionOptions>?                                     configureSubscription = null,
                Action<SubscriptionBuilder<TSubscription, TSubscriptionOptions>>? configureBuilder      = null,
                bool                                                              awaitProduce          = true
            )
            where TSubscription : EventSubscription<TSubscriptionOptions>
            where TProducer : class, IProducer<TProduceOptions>
            where TProduceOptions : class
            where TSubscriptionOptions : SubscriptionOptions {
            builder.Services.TryAddSingleton<TProducer>();
            builder.Services.AddHostedServiceIfSupported<TProducer>();

            builder.AddSubscription<TSubscription, TSubscriptionOptions>(
                subscriptionId,
                b => {
                    b.Configure(configureSubscription);
                    configureBuilder?.Invoke(b);
                    b.AddEventHandler(GetHandler);
                }
            );

            return builder;

            GatewayHandler<TProduceOptions> GetHandler(IServiceProvider sp) {
                var transform = sp.GetRequiredService<RouteAndTransform<TProduceOptions>>();
                var producer  = sp.GetRequiredService<TProducer>();

                return new(new GatewayProducer<TProduceOptions>(producer), transform, awaitProduce);
            }
        }

        /// <summary>
        /// Registers a gateway inside an active-passive group, expecting the router and transformer to be
        /// registered in the service collection as <see cref="IGatewayTransform{TProduceOptions}"/>.
        /// </summary>
        public ActivePassiveBuilder AddGateway<TSubscription, TSubscriptionOptions, TProducer, TProduceOptions, TTransform>(
                string                                                            subscriptionId,
                Action<TSubscriptionOptions>?                                     configureSubscription = null,
                Action<SubscriptionBuilder<TSubscription, TSubscriptionOptions>>? configureBuilder      = null,
                bool                                                              awaitProduce          = true
            )
            where TSubscription : EventSubscription<TSubscriptionOptions>
            where TProducer : class, IProducer<TProduceOptions>
            where TProduceOptions : class
            where TTransform : class, IGatewayTransform<TProduceOptions>
            where TSubscriptionOptions : SubscriptionOptions {
            builder.Services.TryAddSingleton<TTransform>();
            builder.Services.TryAddSingleton<TProducer>();
            builder.Services.AddHostedServiceIfSupported<TProducer>();

            builder.AddSubscription<TSubscription, TSubscriptionOptions>(
                subscriptionId,
                b => {
                    b.Configure(configureSubscription);
                    configureBuilder?.Invoke(b);
                    b.AddEventHandler(GetHandler);
                }
            );

            return builder;

            GatewayHandler<TTransform, TProduceOptions> GetHandler(IServiceProvider sp) {
                var transform = sp.GetRequiredService<TTransform>();
                var producer  = sp.GetRequiredService<TProducer>();

                return new(new GatewayProducer<TProduceOptions>(producer), transform, awaitProduce);
            }
        }
    }
}
