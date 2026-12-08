# 0033: Compatible library assembly identities

Date: 2026-11-28. Status: implemented for owner review.

Retained native payloads can contain assembly-qualified Gloaming types. Keep the compatible
package line's CLR `AssemblyVersion` explicitly at 1.0.0.0, matching the consumed archives,
while NuGet, file and informational versions identify releases independently. This prevents
an SDK-derived package-version change from accidentally changing persisted type identity.

Verify actual DLL/PDB identities and retained native readers against selected archives.
This supplies no assembly resolver or native checkpoint converter; MAF version compatibility,
application executor/message identities and consumer payload readers remain separate proof
obligations. A future CLR identity change requires its own compatibility review. See the
[compatibility contract](../compatibility.md) and [release workflow](../../eng/release/README.md).

## Amendment 2026-12-08: package smoke

The per-capability package profiles and their DLL/PDB metadata verifier were replaced by one
[package smoke consumer](../../tests/PackageSmoke/README.md). It checks that every restored
Gloaming assembly keeps `AssemblyVersion` 1.0.0.0. Symbol matching, Source Link and
informational-version checks are no longer automated; the SDK pack settings own them.
