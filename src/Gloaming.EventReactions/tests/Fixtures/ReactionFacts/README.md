# Reaction facts

Consumer-owned facts for the [native EF reaction tests](../../EventReactions.Tests/EntityFrameworkCore).
The project declares no package, project or framework reference, so its assembly references only
the platform: reactions handle these records without an event marker, base type or
infrastructure dependency on the model. The
[adoption dependency tests](../../../../../tests/Architecture.Tests/AdoptionDependencyTests.cs)
check the declaration and the compiled references.
