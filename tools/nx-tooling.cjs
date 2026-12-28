// Infer a separate affected project for each Node test suite without moving the scripts.
exports.createNodesV2 = [
  "tools/*.test.mjs",
  (files, extra) =>
    files.map((file) => {
      const suite = /^tools\/([a-z0-9-]+)\.test\.mjs$/.exec(file)?.[1];
      if (!suite) throw new Error(`Invalid tooling suite path: ${file}`);
      const inputs = [file, `tools/${suite}.mjs`, "tools/nx-tooling.cjs", ...(extra[suite] ?? [])];
      return [
        file,
        {
          projects: {
            [`tools/checks/${suite}`]: {
              name: `check-${suite}`,
              targets: {
                "test:tooling": {
                  command: `node --test ${file}`,
                  // Subprocess assertions consume plain text, including numeric progress counters.
                  options: { color: false, env: { FORCE_COLOR: "0" } },
                  inputs: [
                    "sharedGlobals",
                    "workspaceDependencies",
                    ...inputs.map((p) => `{workspaceRoot}/${p}`),
                  ],
                },
              },
            },
          },
        },
      ];
    }),
];
