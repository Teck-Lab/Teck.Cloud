import { readFileSync } from "node:fs";

function commit(sha) {
  if (typeof sha !== "string" || !/^[0-9a-f]{40}$/u.test(sha) || sha === "0".repeat(40)) {
    throw new Error("Missing or invalid commit SHA for Gitleaks");
  }
  return sha;
}

export function gitleaksRange(event, payload) {
  switch (event) {
    case "pull_request": {
      const pr = payload.pull_request;
      return `${commit(pr?.base?.sha)}..${commit(pr?.head?.sha)}`;
    }
    case "merge_group": {
      const group = payload.merge_group;
      return `${commit(group?.base_sha)}..${commit(group?.head_sha)}`;
    }
    case "push": {
      const head = commit(payload.after);
      return payload.before === "0".repeat(40) ? head : `${commit(payload.before)}..${head}`;
    }
    case "schedule":
    case "workflow_dispatch":
      return "--all";
    default:
      throw new Error("Unsupported GitHub event for Gitleaks");
  }
}

if (import.meta.main) {
  const payload = JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH, "utf8"));
  console.log(gitleaksRange(process.env.GITHUB_EVENT_NAME, payload));
}
