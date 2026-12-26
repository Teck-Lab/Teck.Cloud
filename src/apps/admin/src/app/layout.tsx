import { ApplicationFrame } from "@teck/ui/blocks/application-frame";
import { Preferences } from "@teck/ui/blocks/preferences";
import { themeFor } from "@teck/ui/lib/preferences";
import type { Metadata } from "next";
import { cookies, headers } from "next/headers";
import { NextIntlClientProvider } from "next-intl";
import { getLocale, getTranslations } from "next-intl/server";
import type { ReactNode } from "react";
import { getAuthSession } from "@/server/auth";
import { AdminSidebar } from "./admin-sidebar";
import { PageBreadcrumb } from "./navigation";
import { savePreference } from "./preferences";
import "./globals.css";

export async function generateMetadata(): Promise<Metadata> {
  const t = await getTranslations();
  const title = t("adminTitle");
  return {
    title: { default: title, template: `%s · ${title}` },
    description: t("adminDescription"),
  };
}

export default async function RootLayout({ children }: Readonly<{ children: ReactNode }>) {
  const t = await getTranslations();

  const locale = await getLocale();
  const preferencesCookie = await cookies();
  const theme = themeFor(preferencesCookie.get("teck-theme")?.value);
  const labels = t.raw("ui");
  const preferences = (
    <Preferences save={savePreference} theme={theme} locale={locale} labels={labels} />
  );
  const profile = await getAuthSession(await headers());
  return (
    <html lang={locale} className={theme}>
      <body className="min-h-screen bg-background text-foreground antialiased">
        <NextIntlClientProvider>
          <a
            href="#main-content"
            className="sr-only focus:not-sr-only focus:absolute focus:left-4 focus:top-4 focus:z-50 focus:rounded-md focus:bg-primary focus:px-4 focus:py-2 focus:text-primary-foreground focus:outline-none focus:ring-2 focus:ring-ring"
          >
            {t("skip")}
          </a>
          <ApplicationFrame
            app={t("admin")}
            menuLabel={labels.menu}
            breadcrumb={<PageBreadcrumb />}
            defaultOpen={preferencesCookie.get("sidebar_state")?.value !== "false"}
            preferences={preferences}
            sidebar={profile && <AdminSidebar name={profile.name} email={profile.email} />}
          >
            {children}
          </ApplicationFrame>
        </NextIntlClientProvider>
      </body>
    </html>
  );
}
