using System.Data.Common;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.ArchitectureTests;

// Signatures that PublicApiShapeTests judges as it judges a package's. Every member of an interface
// here is one case, named for its shape, so a new member needs no entry elsewhere.
public static class PublicApiShapeSamples
{
    public delegate int CustomFunction(int value);

    public interface IAdmitted
    {
        // Kind 1.
        void Configure(Action<StringBuilder> configure);
        void ConfigureWithALongerName(Action<StringBuilder>? configureText = null);
        void ConfigureABuilderForAResource<TContext>(
            Action<DbContextOptionsBuilder<TContext>> configure
        )
            where TContext : DbContext;

        // Kind 2.
        void MemberSelector(Expression<Func<string, int>> member);
        void SelectorOfADisposableMember<T>(Expression<Func<T, JsonDocument>> member);
        void MemberSelectors<T>(params Expression<Func<T, object?>>[] members);

        // Kind 3.
        void HostDelegate(RequestDelegate handler);

        // Kind 4.
        void Selector(Func<string, int> selector);
        void SelectorOfTypeParameters<T, TResult>(Func<T, TResult> selector);
        void SelectorFromAResource(Func<Stream, string> selector);
        void Factory(Func<StringBuilder> create);
        void FactoryOfAComparerForAResource(Func<IEqualityComparer<Stream>> create);
        void FactoryOfATypeParameter<T>(Func<T> create);
        void FactoryOfAComparable<T>(Func<T> create)
            where T : IComparable<T>;

        // Kind 4: the consumer supplies it, when it makes the object or later.
        Func<StringBuilder> FactoryWithAnInitSetter { get; init; }
        Func<StringBuilder> FactoryWithASetter { get; set; }
    }

    public interface IRefusedDelegates
    {
        // More than one argument.
        void TwoArguments(Func<int, int, int> selector);

        // Asynchronous.
        void TaskResult(Func<Task> create);
        void TaskOfAValueResult(Func<int, Task<int>> selector);
        void ValueTaskResult(Func<ValueTask> create);
        void ValueTaskOfAValueResult(Func<int, ValueTask<int>> selector);
        void ValueTasksInAListResult(Func<IReadOnlyList<ValueTask>> create);
        void AsyncSequenceResult(Func<int, IAsyncEnumerable<int>> selector);
        void AsyncSequenceTypeParameterResult<T>(Func<T> create)
            where T : IAsyncEnumerable<int>;
        void AsyncSequenceArgument(Func<IAsyncEnumerable<int>, int> selector);
        void AsyncEnumeratorArgument(Func<IAsyncEnumerator<int>, int> selector);
        void TasksInAConstraintResult<T>(Func<T> create)
            where T : IReadOnlyList<ValueTask>;

        // A result that holds a resource.
        void DisposableResult(Func<IDisposable> open);
        void AsyncDisposableResult(Func<int, IAsyncDisposable> open);
        void DisposablesInAnArrayResult(Func<Stream[]> open);
        void DisposablesInAListResult(Func<IReadOnlyList<Stream>> open);
        void DisposablesInASequenceResult(Func<IEnumerable<Stream>> open);
        void NullableDisposableResult(Func<CancellationTokenRegistration?> open);
        void DisposableTypeParameterResult<T>(Func<T> open)
            where T : Stream;

        // The service provider.
        void ServiceProviderArgument(Func<IServiceProvider, int> create);
        void KeyedServiceProviderArgument(Func<IKeyedServiceProvider, int> create);
        void ServiceProviderTypeParameterArgument<T>(Func<T, int> create)
            where T : IServiceProvider;
        void ServiceProviderResult(Func<IServiceProvider> create);

        // A configure callback of something other than options or a builder.
        void ConfigureWithTheServiceProvider(Action<IServiceProvider> configure);
        void ConfigureWithALazyServiceProvider(Action<Lazy<IServiceProvider>> configure);
        void ConfigureAResource(Action<DbTransaction> configure);
        void ConfigureResourcesInAList(Action<IList<DbConnection>> configure);
        void ConfigureAnAsyncSequence(Action<IAsyncEnumerable<int>> configure);

        // An Expression that is no member selector.
        void ActionExpression(Expression<Action<string>> member);
        void TwoArgumentExpression(Expression<Func<string, string, int>> member);
        void AsynchronousExpression(Expression<Func<string, ValueTask>> member);
        void ServiceProviderExpression(Expression<Func<IServiceProvider, int>> member);
        void CustomDelegateExpression(Expression<CustomFunction> member);
        void DelegateInAnExpression(Expression<Func<string, Func<int>>> member);

        // An Action that is no configure callback.
        void ActionUnderAnotherName(Action<StringBuilder> build);
        void ActionWithoutAnArgument(Action configure);
        void ActionOfTwoArguments(Action<int, int> configure);

        // Neither Func nor Action.
        void CustomDelegateParameter(CustomFunction selector);
        void FrameworkDelegateParameter(Predicate<int> selector);
        void AnyDelegateParameter(Delegate selector);
        void DelegateTypeParameter<T>(T selector)
            where T : Delegate;

        // Inside another type.
        void SelectorsInAList(IReadOnlyList<Func<int, int>> selectors);
        void SelectorsInAnArray(params Func<int, int>[] selectors);
        void FactoryOfAFactory(Func<Func<int>> create);

        // Handed out, so the consumer calls it and not Gloaming.
        Func<int, int> ReturnedSelector();
        void OutParameter(out Func<int> create);

        // A property that the consumer cannot supply the delegate through.
        Func<int> FactoryWithoutASetter { get; }

        // Called for every subscriber, so it selects nothing.
        event Func<int> FactoryEvent;
    }

    public interface IRefusedTuples
    {
        void Parameter((int Left, int Right) pair);
        IReadOnlyList<(int Left, int Right)> ReturnedInAList();
        Tuple<int, int> PropertyValue { get; }
        void SelectorArgument(Func<(int Left, int Right), int> selector);
        void ExpressionArgument(Expression<Func<(int Left, int Right), int>> member);
    }

    // One refused member each, so that a whole type is refused only when the test finds the member.
    public sealed class ConstructorParameter
    {
        public ConstructorParameter(Func<Task> create) { }
    }

    public sealed class Field
    {
        public static readonly Func<int> Create = () => 0;
    }

    public abstract class ProtectedMember
    {
        protected abstract void Run(Func<Task> work);
    }

    public sealed class PropertyWithAPrivateSetter
    {
        public Func<int>? Create { get; private set; }
    }

    public interface IIndexer
    {
        int this[Func<Task> key] { get; }
    }

    public sealed class BaseType : List<Func<int>>;

    public interface INestedProvider
    {
        void M(Func<Lazy<IServiceProvider>, int> create);
    }

    public sealed class ConversionOperator
    {
        public static implicit operator ConversionOperator(Func<Task> create) => new();
    }

    public class ProtectedNestedType
    {
        protected interface INested
        {
            void Run(Func<Task> work);
        }
    }

    public class ProtectedNestedFunction
    {
        protected delegate int Nested(int value);
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class EndpointAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ActionAttribute : Attribute;

    [AttributeUsage(AttributeTargets.All)]
    public sealed class AnyTargetAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class AssemblyMarkAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter)]
    public sealed class EndpointOrParameterAttribute : Attribute;

    // Kind 3: the framework's base class declares the delegate.
    public sealed class FrameworkOverride : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    // Kind 3: the framework's interface declares the delegate.
    public sealed class FrameworkImplementation : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) { }
    }
}
