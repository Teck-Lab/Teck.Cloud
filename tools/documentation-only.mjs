// Use the full no-renames diff so moving code into docs still counts as a deletion.
export function documentationOnly(files) {
  return (
    files.length > 0 &&
    files.every(
      (file) =>
        /\.md$/i.test(file) ||
        /^(?:docs|openspec)\/.+\.(?:png|jpe?g|webp|gif|mmd|mermaid)$/i.test(file),
    )
  );
}

// These scripts run on the developer worker or in test:tooling. Unknown tools
// can be build inputs and must keep normal CI coverage.
export function toolingOnly(files) {
  const code = files.filter((file) => !documentationOnly([file]));
  return (
    code.length > 0 &&
    code.every((file) =>
      /^tools\/(?:[\w.-]+\.test|aspire-preview|steel-preview|steel-viewer)\.mjs$/.test(file),
    )
  );
}
