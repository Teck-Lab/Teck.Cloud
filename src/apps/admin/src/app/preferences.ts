"use server";

import { cookies } from "next/headers";

export async function savePreference(form: FormData) {
  const language = form.get("language");
  const theme = form.get("theme");
  const options = { path: "/", sameSite: "lax" as const, httpOnly: true, maxAge: 365 * 86400 };
  const store = await cookies();
  if (language === "en" || language === "da") store.set("teck-locale", language, options);
  if (theme === "light" || theme === "dark") store.set("teck-theme", theme, options);
}
