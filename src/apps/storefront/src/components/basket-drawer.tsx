"use client";

import { Badge } from "@teck/ui/components/badge";
import { Button, buttonVariants } from "@teck/ui/components/button";
import {
  Sheet,
  SheetContent,
  SheetHeader,
  SheetTitle,
  SheetTrigger,
} from "@teck/ui/components/sheet";
import { ShoppingBagIcon } from "lucide-react";
import Link from "next/link";
import { useTranslations } from "next-intl";
import { useRef, useState } from "react";
import { useBasketStore } from "@/commerce/basket-store";
import { putBasketAction, readBasketSummary } from "@/server/commerce/basket-actions";
import { submitCheckout } from "@/server/commerce/checkout";
import { BasketPreview } from "./basket-preview";

type Result = Awaited<ReturnType<typeof readBasketSummary>>;

export function BasketDrawer({ organizationId }: { organizationId: string }) {
  const t = useTranslations();

  const { basket, confirm } = useBasketStore();
  const [open, setOpen] = useState(false);
  const [result, setResult] = useState<Result | null>(null);
  const request = useRef(0);

  function changeOpen(next: boolean) {
    setOpen(next);
    const id = ++request.current;
    if (!next) return;
    setResult(null);
    readBasketSummary(organizationId)
      .then((response) => {
        if (id !== request.current) return;
        if (response.kind === "loaded") confirm(response.basket);
        setResult(response);
      })
      .catch(() => {
        if (id === request.current) setResult({ kind: "error" });
      });
  }

  const login = result?.kind === "unauthorized";
  return (
    <Sheet open={open} onOpenChange={changeOpen}>
      <SheetTrigger
        aria-label={t("basket")}
        title={t("basket")}
        render={<Button type="button" variant="ghost" size="icon" className="relative" />}
      >
        <ShoppingBagIcon aria-hidden="true" />
        {basket?.selection && (
          <Badge className="absolute -top-0.5 -right-0.5 size-4 justify-center rounded-full p-0">
            1
          </Badge>
        )}
      </SheetTrigger>
      <SheetContent closeLabel={t("closeBasket")}>
        <SheetHeader>
          <SheetTitle>{t("basket")}</SheetTitle>
        </SheetHeader>
        {result?.kind === "loaded" ? (
          <BasketPreview
            scope={result.scope}
            snapshot={result.basket}
            offers={result.offers}
            save={putBasketAction}
            submit={submitCheckout}
            close={() => changeOpen(false)}
          />
        ) : (
          <div className="space-y-4 p-5 text-center text-sm">
            <p role="status" className="py-8 text-muted-foreground">
              {!result ? t("loadingBasket") : login ? t("basketExpired") : t("failure")}
            </p>
            {login ? (
              <Link
                href="/sign-in"
                onClick={() => changeOpen(false)}
                className={buttonVariants({ variant: "link" })}
              >
                {t("signIn")}
              </Link>
            ) : (
              result && (
                <Button type="button" variant="outline" onClick={() => changeOpen(true)}>
                  {t("retry")}
                </Button>
              )
            )}
          </div>
        )}
      </SheetContent>
    </Sheet>
  );
}
