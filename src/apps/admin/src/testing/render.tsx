import { sharedMessages } from "@teck/ui/lib/preferences";
import { type RenderOptions, render as renderReact } from "@testing-library/react";
import { NextIntlClientProvider } from "next-intl";
import type { ReactElement } from "react";
import da from "@/i18n/da.json";
import en from "@/i18n/en.json";

export function render(ui: ReactElement, options?: RenderOptions & { locale?: "en" | "da" }) {
  const { locale = "en", ...rest } = options ?? {};
  return renderReact(ui, {
    wrapper: ({ children }) => (
      <NextIntlClientProvider
        locale={locale}
        timeZone="UTC"
        messages={{ ...(locale === "da" ? da : en), ui: sharedMessages[locale] }}
      >
        {children}
      </NextIntlClientProvider>
    ),
    ...rest,
  });
}
