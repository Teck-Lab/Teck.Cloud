import { localeFor, sharedMessages } from "@teck/ui/lib/preferences";
import { cookies } from "next/headers";
import { getRequestConfig } from "next-intl/server";
import da from "./da.json";
import en from "./en.json";

export default getRequestConfig(async () => {
  const locale = localeFor((await cookies()).get("teck-locale")?.value);
  return {
    locale,
    timeZone: "UTC",
    messages: { ...(locale === "da" ? da : en), ui: sharedMessages[locale] },
  };
});
