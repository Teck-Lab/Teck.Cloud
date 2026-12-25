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
