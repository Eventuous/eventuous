// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Spyglass.Local;

// The tool may run in any directory. Load assets and configuration from its own installation.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseStaticWebAssets();
if (string.IsNullOrEmpty(builder.Configuration["urls"])) builder.WebHost.UseUrls("http://localhost:5177");

builder.Configuration.AddCommandLine(args, new Dictionary<string, string> { ["--service"] = "Spyglass:Services:0:Url" });
builder.Services.AddSingleton(ServiceEndpoint.Read(builder.Configuration));
builder.Services.AddSingleton(_ => new HttpClient(ServiceEndpoint.CreateHandler()) { Timeout = TimeSpan.FromSeconds(15) });
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
