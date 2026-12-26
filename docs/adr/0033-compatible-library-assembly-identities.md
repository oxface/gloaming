# 0033: Compatible library assembly identities

Date: 2026-11-28. Status: Implemented.

A stored payload can contain the assembly-qualified name of a Gloaming type. Every Gloaming assembly
therefore keeps `AssemblyVersion` 1.0.0.0, while the NuGet, file and informational versions identify the
release. A new package version then can't change a stored type name by accident. An
[architecture test](../../tests/Architecture.Tests/PackageDependencyTests.cs) checks the version of every
shipped assembly.

This is no assembly resolver and converts no checkpoint. The compatibility of MAF versions, of the
application's own types and of its payload readers remains a [separate
obligation](../compatibility.md#four-separate-obligations). A change of the assembly version needs a
compatibility review of its own.
