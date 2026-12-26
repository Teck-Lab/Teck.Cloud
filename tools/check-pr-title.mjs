import { readFileSync } from "node:fs";
import lint from "@commitlint/lint";
import load from "@commitlint/load";

const config = await load({ extends: ["@commitlint/config-conventional"] });

async function validateSubject(title, defaultIgnores) {
  if (!title?.trim() || /[\r\n]/u.test(title)) {
    return {
      valid: false,
      errors: [{ message: "Provide one nonempty Conventional Commit title." }],
    };
  }
  return lint(title, config.rules, {
    parserOpts: config.parserPreset?.parserOpts,
    defaultIgnores,
  });
}

export function validateTitle(title) {
  return validateSubject(title, false);
}

export function validateCommitMessage(message) {
  // Git supplies a whole message, including any body and Multica attribution.
  return validateSubject(message.split(/\r?\n/u, 1)[0], true);
}

if (import.meta.main) {
  const result =
    process.argv[2] === "--commit-msg"
      ? await validateCommitMessage(readFileSync(process.argv[3], "utf8"))
      : await validateTitle(process.env.PR_TITLE);
  for (const error of result.errors) console.error(error.message);
  if (!result.valid) process.exitCode = 1;
}
