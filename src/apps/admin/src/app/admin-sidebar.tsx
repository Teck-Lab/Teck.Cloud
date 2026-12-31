"use client";
import { ApplicationSidebar } from "@teck/ui/blocks/application-sidebar";
import { SearchField } from "@teck/ui/blocks/search-field";
import { useSidebar } from "@teck/ui/components/sidebar";
import { useRouter } from "next/navigation";
import { useTranslations } from "next-intl";
import { useCallback, useEffect, useMemo, useRef } from "react";
import { Navigation } from "./navigation";
import { createSearch } from "./search";
import { signOutAction } from "./sign-in/actions";

export function AdminSidebar({ name, email }: { name?: string; email?: string }) {
  const { isMobile, open, setOpen, setOpenMobile } = useSidebar();
  const input = useRef<HTMLInputElement>(null);
  const pendingFocus = useRef(false);
  const focusSearch = useCallback(() => {
    if (input.current) {
      input.current.focus();
      input.current.select();
    } else {
      pendingFocus.current = true;
      if (isMobile) setOpenMobile(true);
      else setOpen(true);
    }
  }, [isMobile, setOpen, setOpenMobile]);

  const attachInput = useCallback((element: HTMLInputElement | null) => {
    input.current = element;
    if (element && pendingFocus.current) {
      pendingFocus.current = false;
      element.focus();
    }
  }, []);

  useEffect(() => {
    function handleShortcut(event: KeyboardEvent) {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        focusSearch();
      }
    }
    document.addEventListener("keydown", handleShortcut);
    return () => document.removeEventListener("keydown", handleShortcut);
  }, [focusSearch]);
  const t = useTranslations();
  const router = useRouter();
  const search = useMemo(
    () =>
      createSearch([
        { title: t("dashboard"), description: t("administration"), href: "/" },
        { title: t("orders"), description: t("reviewOrders"), href: "/orders" },
        { title: t("workQueue"), description: t("queueHelp"), href: "/orders/queue" },
        { title: t("offers"), description: t("reviewOffers"), href: "/offers" },
      ]),
    [t],
  );
  return (
    <ApplicationSidebar
      app={t("admin")}
      labels={t.raw("ui")}
      profile={{ name, email }}
      onLogout={signOutAction}
      search={
        <SearchField
          inputRef={attachInput}
          onExpand={!isMobile && !open ? focusSearch : undefined}
          label={t("search")}
          empty={t("noMatches")}
          search={search}
          onSelect={(item) => {
            setOpenMobile(false);
            if (item.href) router.push(item.href);
          }}
        />
      }
    >
      <Navigation />
    </ApplicationSidebar>
  );
}
