namespace MessagingThroughput;

// Where compose.yaml puts the containers. The addresses are those of the containers themselves, so
// that no port proxy sits between the program and a server.
internal static class Containers
{
    public const string Prefix = "gloaming-throughput-";
    public const string PostgresHost = "172.31.77.10";
    public const int PostgresPort = 5432;
    public const string SqlServerHost = "172.31.77.11";
    public const int SqlServerPort = 1433;
    public const string KafkaBootstrap = "172.31.77.12:9092";

    // For disposable containers that publish no port.
    public const string Password = "Throwaway-local-1!";
}
