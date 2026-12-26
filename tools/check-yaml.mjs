import { readFileSync } from "node:fs";
import { LineCounter, parseAllDocuments } from "yaml";

export function yamlErrors(source) {
  const lineCounter = new LineCounter();
  const documents = parseAllDocuments(source, { lineCounter, prettyErrors: false });
  return documents.flatMap((doc) =>
    doc.errors.map(({ code, pos }) => {
      const { line, col } = lineCounter.linePos(pos[0]);
      return `${line}:${col} ${code}`;
    }),
  );
}

if (import.meta.main) {
  for (const path of process.argv.slice(2)) {
    for (const error of yamlErrors(readFileSync(path, "utf8"))) {
      console.error(`${path}:${error}`);
      process.exitCode = 1;
    }
  }
}
