using Gloaming.ActorIdentity;

namespace Gloaming.ActorIdentity.Tests;

public sealed class IdentityAndContextTests
{
    [Fact]
    public void ActorKey_Null_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => new ActorId(null!));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void ActorKey_Blank_IsRejected(string key) =>
        Assert.Throws<ArgumentException>(() => new ActorId(key));

    [Theory]
    [InlineData("ACME", "acme")]
    [InlineData("é", "e\u0301")]
    [InlineData(" 42", "42")]
    [InlineData("42 ", "42")]
    [InlineData("00042", "42")]
    public void ActorKeys_ThatLookAlike_AreKeptExactlyAndCompareOrdinally(
        string first,
        string second
    )
    {
        var actor = new ActorId(first);
        Assert.Equal(first, actor.Value);
        Assert.Equal(actor, new ActorId(first));
        Assert.NotEqual(actor, new ActorId(second));
    }

    [Fact]
    public void HumanOrSystemActor_OnCreation_RequiresAKeyAndIsDistinctByKind()
    {
        Assert.Throws<ArgumentNullException>(() => Actor.Human(null!));
        Assert.Throws<ArgumentNullException>(() => Actor.System(null!));
        Actor human = Actor.Human(new ActorId("42"));
        Actor system = Actor.System(new ActorId("42"));
        Assert.Equal(human, Actor.Human(new ActorId("42")));
        Assert.Equal(system, Actor.System(new ActorId("42")));
        Assert.NotEqual(human, system);
        Assert.NotEqual(human, Actor.Anonymous);
        Assert.Equal(ActorKind.Anonymous, Actor.Anonymous.Kind);
        Assert.Null(Actor.Anonymous.Id);
    }

    [Fact]
    public void Context_WithoutAnActor_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => new ActorContext(null!));

    [Fact]
    public void Initiator_SetOrOmitted_IsKeptAsGivenAndDoesNotIdentifyAnAnonymousActor()
    {
        Actor human = Actor.Human(new ActorId("user-42"));
        Actor workflow = Actor.System(new ActorId("workflow"));
        var deferred = new ActorContext(workflow, human);
        var fresh = new ActorContext(workflow);
        var anonymous = new ActorContext(Actor.Anonymous, human);
        var anonymousOrigin = new ActorContext(workflow, Actor.Anonymous);
        Assert.Equal(workflow.Id, deferred.RequireIdentifiedActor().Id);
        Assert.Same(human, deferred.Initiator);
        Assert.Null(fresh.Initiator);
        Assert.NotEqual(deferred, fresh);
        Assert.Same(Actor.Anonymous, anonymousOrigin.Initiator);
        Assert.Throws<IdentifiedActorRequiredException>(() => anonymous.RequireIdentifiedActor());
    }

    [Fact]
    public void IdentifiedActor_FromAHumanOrSystemActor_HasThatActorsKindAndId()
    {
        var id = new ActorId("42");
        IdentifiedActor human = new ActorContext(Actor.Human(id)).RequireIdentifiedActor();
        IdentifiedActor system = new ActorContext(Actor.System(id)).RequireIdentifiedActor();
        Assert.Equal((ActorKind.Human, "42"), (human.Kind, human.Id.Value));
        Assert.Equal((ActorKind.System, "42"), (system.Kind, system.Id.Value));
    }

    [Fact]
    public void MissingContext_OnRequiringAnIdentifiedActor_IsRejected()
    {
        ActorContext absent = null!;
        Assert.Throws<ArgumentNullException>(() => absent.RequireIdentifiedActor());
    }

    [Fact]
    public void ActorKindValues_AsNumbers_StayFixedAndLeaveZeroUndefined()
    {
        Assert.Equal(1, (int)ActorKind.Anonymous);
        Assert.Equal(2, (int)ActorKind.Human);
        Assert.Equal(3, (int)ActorKind.System);
        Assert.False(Enum.IsDefined((ActorKind)0));
    }
}
