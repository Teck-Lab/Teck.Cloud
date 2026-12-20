import { randomUUID } from "node:crypto";
import { readFileSync, writeFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

const config = new URL("../../../../.multica/", import.meta.url);

export function renderDeclaration(host) {
  if (!/^preview-[a-z0-9-]+(?:\.[a-z0-9-]+)+\.[a-z]+$/.test(host ?? "")) {
    throw new Error("Specify the Access-protected worker hostname.");
  }
  return readFileSync(new URL("preview.toml.in", config), "utf8")
    .replaceAll("@HOST@", host)
    .replaceAll("@ID@", randomUUID().replaceAll("-", ""));
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const host = readFileSync(`/tmp/teck-preview-${process.getuid()}/hostname`, "utf8").trim();
  const declaration = renderDeclaration(host);
  writeFileSync(new URL("environments.toml", config), declaration, { flag: "wx" });
  console.log(
    "Prepared .multica/environments.toml. Start login from the issue sidebar or multica env start login.",
  );
}
