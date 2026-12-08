using Gloaming.Messaging.RabbitMQ;

string endpoint = Environment.GetEnvironmentVariable("GLOAMING_PACKAGE_TEST_RABBITMQ_URI")
    ?? throw new InvalidOperationException("A disposable RabbitMQ URI is required.");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = deadline.Token;
var session = await RabbitMqSession.OpenAsync(
    factory =>
    {
        factory.Uri = new Uri(endpoint);
        factory.AutomaticRecoveryEnabled = false;
    },
    new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),
    token
);
RabbitMQ.Client.IChannel channel;
await using (session)
{
    channel = await session.CreateChannelAsync(cancellationToken: token);
    if (!channel.IsOpen)
        throw new InvalidOperationException("The installed package did not acquire a channel.");
}

if (channel.IsOpen)
    throw new InvalidOperationException("The session did not close its owned channel.");

Console.WriteLine("PASS RabbitMQ channel acquisition and cleanup from the installed package");
