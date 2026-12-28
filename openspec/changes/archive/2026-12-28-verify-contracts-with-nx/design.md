## Context

HTTP examples are inline, event fixtures wrap messages, and Commerce has two Protobuf versions. The existing tests enforce additional domain and frozen contract rules.

## Decisions

Pin Redocly, oasdiff, Buf and Ajv in Bun. Use Nx commands and explicit inputs. Compare HTTP and gRPC against local Git history using the CI baseline or the local branch point. Cache only deterministic validation. Keep domain tests and code generation checks. No schema or runtime changes.

## Risks and verification

Check actual tools on published inputs, incompatible edits, missing history and isolated changes. A comparison cannot report success on a missing baseline. The first empty tree represents no previous contracts. Verify the CI command with the existing checkout and validate the workflow. Roll back by reverting tooling and configuration together.
