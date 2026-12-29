# Contract changes

Read the relevant domain README and follow the [verification commands](README.md#verify-from-the-repository-root).

- Check producers and consumers before changing a published field, route, schema
  ID or Protobuf tag. Keep compatibility fixtures alongside their version.
- Keep examples synthetic and executable. Update the relevant transport
  tests and CLI inputs when changing expectations.
- Regenerate affected clients from their inputs. Check the [Nx graph](../docs/architecture/overview.md#nx-project-graph)
  and linked project files when adding or moving inputs.
- Put implementation guidance in [docs](../docs/README.md). Keep service OpenAPI
  generation with the [FastEndpoints host](../docs/architecture/service-structure.md).
