const [changed, projects, ...extra] = process.argv.slice(2);

function invalidInput() {
  console.error("Invalid Kubernetes selection input");
  process.exit(1);
}

if (extra.length || (changed !== "true" && changed !== "false") || projects === undefined) {
  invalidInput();
}

let affected;
try {
  affected = JSON.parse(projects);
} catch {
  invalidInput();
}
if (!Array.isArray(affected) || affected.some((project) => typeof project !== "string")) {
  invalidInput();
}

const resolverChanged = changed === "true";
let runMode = affected.length ? "affected" : "none";
if (resolverChanged && !affected.includes("Kind.E2ETests")) {
  runMode = "full-explicit";
}
console.log(JSON.stringify({ resolver_changed: resolverChanged, affected, run_mode: runMode }));
