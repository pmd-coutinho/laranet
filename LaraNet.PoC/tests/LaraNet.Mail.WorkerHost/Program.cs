using System.Data.Common;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Mail.WorkerHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// dotnet LaraNet.Mail.WorkerHost.dll <connection string> setup
// dotnet LaraNet.Mail.WorkerHost.dll <connection string> dispatch <marker> <count>
// dotnet LaraNet.Mail.WorkerHost.dll <connection string> queue:work database ... (LaraNet's queue:work)
// MAIL_PORT: the SMTP port on 127.0.0.1. MAIL_CRASH_AFTER_SEND=1: kill the process after the first accepted message.
// QUEUE_RETRY_AFTER: the connection's retry_after in seconds (default 3).
var connectionString = args[0];
var command = args[1..];

var services = new ServiceCollection();
services.AddLogging();
var dataSource = NpgsqlDataSource.Create(connectionString);
services.AddSingleton(dataSource);
services.AddSingleton<DbDataSource>(dataSource);
services.AddQueue(queue => queue.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>(),
    o => o.RetryAfter = int.Parse(Environment.GetEnvironmentVariable("QUEUE_RETRY_AFTER") ?? "3", System.Globalization.CultureInfo.InvariantCulture)));
services.AddMail(mail =>
{
    mail.AppName = "LaraNet Mail";
    mail.From = new Address("worker@example.com", "Worker");
    var port = int.Parse(Environment.GetEnvironmentVariable("MAIL_PORT") ?? "19390", System.Globalization.CultureInfo.InvariantCulture);
    var smtp = new SmtpOptions { Host = "127.0.0.1", Port = port, AutoTls = false, Timeout = 30 };
    // A queued mailable keeps the mailer it was queued with ("smtp"), so the crash wraps that mailer itself.
    var crash = Environment.GetEnvironmentVariable("MAIL_CRASH_AFTER_SEND") == "1";
    mail.Add("smtp", (_, _) => crash ? new CrashAfterSendTransport(new SmtpTransport(smtp)) : new SmtpTransport(smtp));
    mail.Default = "smtp";
});
await using var provider = services.BuildServiceProvider();

switch (command[0])
{
    case "setup":
        await new DatabaseQueue(provider, dataSource).EnsureTableAsync();
        await new DatabaseFailedJobProvider(dataSource).EnsureTableAsync();
        Console.WriteLine("ready");
        return 0;
    case "dispatch":
    {
        var marker = command[1];
        var count = int.Parse(command[2], System.Globalization.CultureInfo.InvariantCulture);
        await using var scope = provider.CreateAsyncScope();
        var mail = scope.ServiceProvider.GetRequiredService<IMailManager>();
        for (var i = 0; i < count; i++)
            await mail.To(new Address($"customer{i}@example.com")).SendAsync(new ReceiptMail { Marker = marker, Index = i });
        Console.WriteLine("dispatched " + count);
        return 0;
    }
    default:
        return await QueueCommands.RunAsync(provider, command);
}
