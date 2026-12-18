# Dependency resolver compatibility observations

The new dependency resolver must match the legacy resolver for now, including
behaviors that may be surprising or incorrect. These observations record behavior
to preserve during migration; they are not decisions to keep it permanently.
Any intentional behavior change requires a separate compatibility decision.

| Scenario | Legacy behavior and impact | Regression test | Later decision |
|---|---|---|---|
| Root references A; A depends on B `(,2.0.0)`; central transitive pin B `2.0.0` depends on C `2.0.0`. | Reports NU1109 and NU1608 and fails restore, although the pin is above the upper bound rather than below a minimum. The resolved graph still contains B and C. | `ResolverRegression_PinOutsideUpperBound_PreservesPinnedPackageAndChildren` | Decide whether an upper-bound violation should only warn, as in the corresponding bounded-range case. See [NuGet/Home#14774](https://github.com/NuGet/Home/issues/14774). |
| Root references projects E and P2; P2 requests package E `>=2` but resolves E 3, which depends on G; root centrally pins G 2. | Although package E is selected, include-flag traversal starts from the direct E project. G is absent from the include-flag graph, so restore reports NU1000 as well as NU1603 and fails. | `ResolverRegression_PackageWithNameOfDirectProjectAndPinnedDependency_MatchesLegacy` | Decide whether a project/package name collision should instead preserve the selected package's include flags and avoid NU1000. |
| Root requests C 1 and X; X declares C 2, C 3 and V; V declares C 3. Reverse X's C declaration order. | Legacy treats V's C as a potential downgrade when C 2 is first, but eclipses it when C 3 is first. The legacy graph analysis consequently contains a different set of downgrade paths. | `ResolverRegression_DowngradedSiblingLeaves_MatchLegacy` | Decide whether duplicate same-name declarations should be order-independent. |
| Root centrally pins X 1 and references project M, which declares X without a version. | Legacy includes X 1 unless M marks the declaration `PrivateAssets=All`; a versionless declaration alone can therefore bring a pinned package into the graph. | `ResolverRegression_VersionlessDeclarationReachesCentralPin_MatchesLegacy` | Decide whether a versionless declaration should cause a transitive pin to be included. |
| Two root dependencies lead to upper-bound violations of different packages. Reverse the root declaration order. | NU1608 messages appear in accepted graph order, so their order in the lock file changes even when the resolved packages are the same. | `ResolverRegression_UpperBoundWarningsFollowAcceptedGraphOrder` | Decide whether diagnostic ordering should become order-independent. |
| Root depends on A and B; A depends on X 1, which depends on Y 2; B depends on Y 1, which depends on X 2. | Conflict resolution can leave X and Y unsettled and report NU1106 for both; the lock file retains both versions. | `ResolverRegression_GraphLeftUnsettled_IsCreatedLikeLegacy` | Decide how unresolved competing versions should be represented and reported. |

Other declaration-order differences have been observed in generated graphs.
Each must be characterized before deciding whether it is a bug or an intentional
ordering rule. An ordering difference does not by itself permit a new-versus-legacy
mismatch for either order.

The legacy walker does not implement transitive package pruning. Differences
caused by the new resolver's pruning are intentional and are not compatibility
bugs; shared project processing still applies pruning-related flags to direct
references.
