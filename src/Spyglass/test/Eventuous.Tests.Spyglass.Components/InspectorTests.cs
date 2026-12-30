// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Text.Json;
using Eventuous.Spyglass.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Eventuous.Tests.Spyglass.Components.BookingExample;

namespace Eventuous.Tests.Spyglass.Components;

public class InspectorTests {
    [Test]
    public async Task Displays_readable_json_in_payload_state_and_diff_as_text() {
        var data = JsonElement.Parse("""{"caf\u00e9":"Jos\u00e9 O'Brien \u002B01:00 <em>guest</em>"}""");
        var events = new InspectorEvent[] { new("Created", JsonElement.Parse("{}")), new("Updated", data) };

        await Render(
            (_, _, version, _) => Task.FromResult(new InspectorSnapshot(version == 0 ? events[0].Payload : data, events)),
            async view => {
                await view.Load("example");
                await Assert.That(view.Html).Contains("""$["café"]""");
                await Assert.That(view.Html.Split("José O'Brien +01:00 <em>guest</em>").Length).IsEqualTo(4);
                await Assert.That(view.Markup).DoesNotContain("<em>guest</em>");
            }
        );
    }

    [Test]
    public async Task Shows_the_event_that_sets_paid_and_the_one_that_clears_the_balance() {
        var versions = new List<int>();

        await Render(
            (_, _, version, _) => {
                versions.Add(version);

                return Task.FromResult(At(version));
            },
            async view => {
                await Assert.That(view.Html).Contains("BookRoom, RecordPayment");
                await view.Load("booking-42");
                await Assert.That(versions.SequenceEqual([-1, 1])).IsTrue();
                await Assert.That(view.Html).Contains("3 events");
                await Assert.That(view.Html).Contains("BookingFullyPaid");
                await Assert.That(view.Html).Contains("$.paid");
                await Assert.That(view.Html).Contains(">false</code>");
                await Assert.That(view.Html).Contains(">true</code>");
                await Assert.That(view.Html).Contains("fullyPaidAt");

                versions.Clear();
                await view.Select(1);
                await Assert.That(versions.SequenceEqual([1, 0])).IsTrue();
                await Assert.That(view.Html).Contains("$.outstanding.amount");
                await Assert.That(view.Html).Contains(">150</code>");
                await Assert.That(view.Html).Contains(">0</code>");
                await Assert.That(view.Html).Contains("$.payments[0]");
                await Assert.That(view.Html).Contains("Added");
                await Assert.That(view.Html).Contains("\"paid\": false");
                await Assert.That(view.Html).DoesNotContain("$.paid");
                await Assert.That(view.Html).DoesNotContain("fullyPaidAt");

                versions.Clear();
                await view.Select(0);
                await Assert.That(versions.SequenceEqual([0])).IsTrue();
                await Assert.That(view.Html).Contains("no previous state");
                await Assert.That(view.Html).Contains("roomId");
                await Assert.That(view.Html).DoesNotContain("<table");

                versions.Clear();
                await view.Load("booking-42");
                await Assert.That(versions.SequenceEqual([-1, 1])).IsTrue();
                await Assert.That(view.Html).Contains("$.paid");
            }
        );
    }

    [Test]
    public async Task Resolves_a_standalone_state_by_registry_id_and_preserves_the_entity_id() {
        var calls = new List<(Guid, string, int)>();

        await Render(
            (type, id, version, _) => {
                calls.Add((type, id, version));

                return Task.FromResult(Standalone);
            },
            async view => {
                await Assert.That(view.Html).Contains("PaymentState · Standalone state");
                view.Inspector.TypeId = Payment.Id;
                await view.Load("pay #42");

                await Assert.That(calls.Single()).IsEqualTo((Payment.Id, "pay #42", -1));
                await Assert.That(view.Html).Contains("no previous state");
                await Assert.That(view.Html).Contains("\"bookingId\": \"booking-42\"");
                await Assert.That(view.Html).DoesNotContain("BookRoom");
            }
        );
    }

    [Test]
    public async Task Explains_empty_registry_blank_id_and_empty_history() {
        var calls = 0;

        await Render(
            (_, _, _, _) => {
                calls++;

                return Task.FromResult(new InspectorSnapshot(JsonElement.Parse("null"), []));
            },
            async view => {
                await view.Load("  ");
                await Assert.That(calls).IsEqualTo(0);
                await Assert.That(view.Html).Contains("disabled");
                await view.Load("missing");
                await Assert.That(calls).IsEqualTo(1);
                await Assert.That(view.Html).Contains("No events found");

                await view.SetRegistry([]);
                await Assert.That(view.Html).Contains("No registered types");
                await Assert.That(view.Html).DoesNotContain("<form");
            }
        );
    }

    [Test]
    public async Task Renders_removed_and_added_nulls_distinctly_from_absent_values() {
        await Render(
            (_, _, version, _) => {
                var state = version == 1 ? """{"previous":null}""" : """{"current":null}""";

                return Task.FromResult(At(version) with { State = JsonElement.Parse(state) });
            },
            async view => {
                await view.Load("example");
                await Assert.That(view.Html).Contains("$.previous");
                await Assert.That(view.Html).Contains("Removed");
                await Assert.That(view.Html).Contains("$.current");
                await Assert.That(view.Html).Contains("Added");
                await Assert.That(view.Html).Contains(">null</code>");
                await Assert.That(view.Html).Contains("Absent");
            }
        );
    }

    [Test]
    public async Task Shows_only_the_loaders_public_error_message() {
        await Render(
            (_, _, _, _) => throw new InspectorLoadException("Refresh types", new InvalidOperationException("private details")),
            async view => {
                await view.Load("booking-42");
                await Assert.That(view.Html).Contains("Refresh types");
                await Assert.That(view.Html).DoesNotContain("private details");
            }
        );
    }

    [Test]
    public async Task Preserves_current_state_on_comparison_failure_and_allows_retry() {
        var fail = true;

        await Render(
            (_, _, version, _) => fail && version == 1
                ? throw new InvalidOperationException("private service details")
                : Task.FromResult(At(version)),
            async view => {
                await view.Load("booking-42");
                await Assert.That(view.Html).Contains("Could not compare");
                await Assert.That(view.Html).Contains("\"paid\": true");
                await Assert.That(view.Html).DoesNotContain("private service details");
                await Assert.That(view.Html).DoesNotContain("<table");

                fail = false;
                await view.Select(2);
                await Assert.That(view.Html).Contains("$.paid");
                await Assert.That(view.Html).DoesNotContain("Could not compare");
            }
        );
    }

    [Test]
    public async Task Rejects_a_late_comparison_even_if_the_loader_ignores_cancellation() {
        var pending = new TaskCompletionSource<InspectorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token   = CancellationToken.None;

        await Render(
            (_, _, version, cancellation) => {
                if (version != 0) return Task.FromResult(At(version));

                token = cancellation;

                return pending.Task;
            },
            async view => {
                await view.Load("booking-42");
                var slow = view.Select(1);
                await Assert.That(view.Html).Contains("Comparing with v0");
                await Assert.That(view.Html).Contains("\"paid\": false");
                await view.Select(2);
                await Assert.That(token.IsCancellationRequested).IsTrue();
                pending.SetResult(At(0));
                await slow;
                await Assert.That(view.Html).Contains("$.paid");
                await Assert.That(view.Html).DoesNotContain("$.outstanding.amount");
            }
        );
    }

    [Test]
    public async Task Changing_id_discards_a_pending_load_before_it_can_request_a_comparison() {
        var pending = new TaskCompletionSource<InspectorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls   = 0;

        await Render(
            (_, _, _, _) => {
                calls++;

                return pending.Task;
            },
            async view => {
                var slow = view.Load("booking-42");
                view.Inspector.EntityId = "booking-43";
                pending.SetResult(At(-1));
                await slow;
                await Assert.That(calls).IsEqualTo(1);
                await Assert.That(view.Html).DoesNotContain("Timeline");
            }
        );
    }

    [Test]
    public async Task Changing_registry_cancels_a_request_and_ignores_a_late_error() {
        var pending = new TaskCompletionSource<InspectorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token   = CancellationToken.None;

        await Render(
            (type, _, _, cancellation) => {
                if (type == Payment.Id) return Task.FromResult(Standalone);

                token = cancellation;

                return pending.Task;
            },
            async view => {
                var slow = view.Load("booking-42");
                await Assert.That(view.Html).Contains("Loading event history");
                await view.SetRegistry([Payment]);
                await Assert.That(token.IsCancellationRequested).IsTrue();
                await Assert.That(view.Inspector.EntityId).IsEmpty();
                await view.Load("pay-1");
                pending.SetException(new InvalidOperationException());
                await slow;
                await Assert.That(view.Html).DoesNotContain("Could not load");
                await Assert.That(view.Html).Contains("PaymentRecorded");
                await Assert.That(view.Html).DoesNotContain("RoomBooked");
            }
        );
    }

    static async Task Render(InspectorLoad load, Func<View, Task> test) {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new StaticHtmlRenderer(services, NullLoggerFactory.Instance);

        await renderer.Dispatcher.InvokeAsync(() => {
            var inspector  = new SpyglassInspector();
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> {
                [nameof(inspector.Registry)] = new[] { Booking, Payment },
                [nameof(inspector.Load)]     = load
            });
            var root = renderer.BeginRenderingComponent(inspector, parameters);

            return test(new(inspector, root));
        });
    }

    class View(SpyglassInspector inspector, HtmlRootComponent root) {
        public SpyglassInspector Inspector { get; } = inspector;
        public string Markup => root.ToHtmlString();
        public string Html   => WebUtility.HtmlDecode(Markup);

        public Task Load(string id) {
            Inspector.EntityId = id;

            return EventCallback.Factory.Create(Inspector, Inspector.ReloadAsync).InvokeAsync();
        }

        public Task Select(int version) => EventCallback.Factory.Create(Inspector, () => Inspector.SelectAsync(version)).InvokeAsync();

        public Task SetRegistry(InspectorType[] registry)
            => Inspector.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(Inspector.Registry)] = registry }));
    }
}
