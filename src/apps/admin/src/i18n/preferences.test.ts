import { expect, test } from "bun:test";
import { localeFor, themeFor } from "@teck/ui/lib/preferences";
import da from "./da.json";
import en from "./en.json";

test("only supported appearance preferences are accepted", () => {
  expect(localeFor("da")).toBe("da");
  expect(localeFor("de")).toBe("en");
  expect(themeFor("dark")).toBe("dark");
  expect(themeFor("invalid")).toBe("light");
});

test("Danish covers every English message and preserves placeholders", () => {
  expect(Object.keys(da).sort()).toEqual(Object.keys(en).sort());
  for (const key of Object.keys(en) as (keyof typeof en)[]) {
    expect(da[key].trim()).not.toBe("");
    expect(da[key].match(/\{\w+\}/g)?.sort()).toEqual(en[key].match(/\{\w+\}/g)?.sort());
  }
});
