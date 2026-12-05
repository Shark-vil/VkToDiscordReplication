using VkToDiscordReplication;

string appVersion = typeof(App).Assembly.GetName().Version!.ToString(3);
Console.WriteLine($"VkToDiscordReplication {appVersion}");

var app = new App();
await app.RunAsync();
