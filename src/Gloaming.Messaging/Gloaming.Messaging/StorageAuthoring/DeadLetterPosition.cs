namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The keyset position of one dead letter, which a page query reads strictly
/// after.</summary>
/// <param name="DeadLetteredAt">The dead letter's database time, in UTC.</param>
/// <param name="MessageId">The dead letter's message identity.</param>
public readonly record struct DeadLetterPosition(DateTimeOffset DeadLetteredAt, Guid MessageId);
