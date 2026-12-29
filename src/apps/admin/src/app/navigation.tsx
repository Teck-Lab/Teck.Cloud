"use client";
import { ApplicationBreadcrumb, ApplicationMenu } from "@teck/ui/blocks/application-menu";
import Link from "next/link";
import { usePathname } from "next/navigation";
import { useTranslations } from "next-intl";

const routes = {
  dashboard: "/",
  orders: "/orders",
  workQueue: "/orders/queue",
} as const;

function isQueuePath(pathname: string): boolean {
  return pathname === routes.workQueue || pathname.startsWith(`${routes.workQueue}/`);
}

export function Navigation() {
  const pathname = usePathname();
  const t = useTranslations();
  function item(icon: keyof typeof routes) {
    const href = routes[icon];
    const active =
      icon === "orders"
        ? pathname === href || (pathname.startsWith(`${href}/`) && !isQueuePath(pathname))
        : pathname === href || pathname.startsWith(`${href}/`);
    return {
      icon: icon === "workQueue" ? ("orders" as const) : icon,
      label: t(icon),
      link: <Link href={href} />,
      active,
    };
  }
  return (
    <ApplicationMenu
      label={t("admin")}
      section={t("ui.platform")}
      items={[item("dashboard"), item("orders"), item("workQueue")]}
    />
  );
}

export function PageBreadcrumb() {
  const pathname = usePathname();
  const t = useTranslations();
  const queue = isQueuePath(pathname);
  const orderArea = pathname === routes.orders || pathname.startsWith(`${routes.orders}/`);
  const segments = pathname.split("/").filter(Boolean);
  const workspace = orderArea && !queue && segments.length === 2;
  const detail = orderArea && !queue && segments.length >= 3;
  const current = Object.entries(routes).find(([, href]) => href === pathname);
  if (!workspace && !detail && !queue && !current) return null;
  const page = queue
    ? t("workQueue")
    : workspace
      ? t("workspaceTitle")
      : detail
        ? t("order")
        : t(current?.[0] ?? "dashboard");
  const nested = queue || workspace || detail;
  return (
    <ApplicationBreadcrumb
      label={t("ui.breadcrumbs")}
      app={t("admin")}
      parent={nested ? <Link href={routes.orders}>{t("orders")}</Link> : undefined}
      page={page}
    />
  );
}
