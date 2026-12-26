"use client";

import { Card, CardContent } from "@teck/ui/card";
import { Button, buttonVariants } from "@teck/ui/components/button";
import { SheetFooter } from "@teck/ui/components/sheet";
import { Trash2Icon } from "lucide-react";
import Link from "next/link";
import { useLocale, useTranslations } from "next-intl";
import { useState } from "react";
import { CheckoutControls, type CheckoutControlsProps } from "@/checkout/controls";
import { summarizeBasket } from "@/commerce/basket-summary";
import { addonName, offerName } from "@/commerce/catalog-labels";
import { type BasketView, formatMoney, type OfferView } from "@/commerce/contracts";
import { type BasketSave, useBasketAuthority } from "./basket-editor";

interface PreviewProps extends Pick<CheckoutControlsProps, "scope" | "submit" | "navigate"> {
  snapshot: BasketView;
  offers: OfferView[];
  save: BasketSave;
  close: () => void;
}

function RemoveButton({ name, remove }: { name: string; remove: () => void }) {
  const t = useTranslations();
  const label = t("removeItem", { item: name });
  return (
    <Button
      type="button"
      variant="ghost"
      size="icon"
      aria-label={label}
      title={label}
      onClick={remove}
    >
      <Trash2Icon aria-hidden="true" />
    </Button>
  );
}

export function BasketPreview({
  snapshot,
  scope,
  offers,
  save,
  submit,
  navigate,
  close,
}: PreviewProps) {
  const t = useTranslations();
  const locale = useLocale();
  const [checkingOut, setCheckingOut] = useState(false);
  const { basket, saveSelection, pending, feedback, readOnly } = useBasketAuthority({
    basket: snapshot,
    save,
    refreshHref: "/basket",
  });
  const summary = summarizeBasket(basket, offers);
  if (summary.kind === "empty")
    return (
      <>
        <p role="status" className="flex-1 px-5 py-12 text-center text-sm text-muted-foreground">
          {t("emptyBasket")}
        </p>
        <Link href="/catalog" onClick={close} className={buttonVariants({ className: "m-4" })}>
          {t("browse")}
        </Link>
      </>
    );

  const plan = offerName(summary.offerId, summary.name, t);
  function remove(addonCode?: string) {
    if (pending || checkingOut || readOnly || !basket.selection) return;
    const selection =
      addonCode === undefined
        ? null
        : {
            ...basket.selection,
            addOnCodes: basket.selection.addOnCodes.filter((code) => code !== addonCode),
          };
    void saveSelection({ scope, expectedRevision: basket.revision, selection });
  }
  return (
    <>
      <div className="min-h-0 flex-1 overflow-y-auto p-5">
        <fieldset
          disabled={pending || checkingOut || readOnly}
          className="min-w-0"
          aria-busy={pending}
        >
          <legend className="sr-only">{t("basket")}</legend>
          <Card>
            <CardContent className="p-4">
              <div className="flex items-center gap-2 text-sm font-semibold">
                <h3 className="flex-1 wrap-anywhere">{plan}</h3>
                {summary.basePrice && !summary.priceChanged && (
                  <span className="tabular-nums">{formatMoney(summary.basePrice, locale)}</span>
                )}
                <RemoveButton name={plan} remove={() => remove()} />
              </div>
              {summary.addons.length > 0 && (
                <div className="mt-3 border-t pt-3">
                  <p className="text-xs font-medium text-muted-foreground">{t("addons")}</p>
                  <ul className="mt-2 space-y-2 border-l-2 pl-3 text-sm">
                    {summary.addons.map((item) => {
                      const name = addonName(item.code, item.displayName, t);
                      return (
                        <li key={item.code} className="flex items-center gap-2">
                          <span className="flex-1 wrap-anywhere">{name}</span>
                          {item.price && !summary.priceChanged && (
                            <span className="tabular-nums">{formatMoney(item.price, locale)}</span>
                          )}
                          <RemoveButton name={name} remove={() => remove(item.code)} />
                        </li>
                      );
                    })}
                  </ul>
                </div>
              )}
            </CardContent>
          </Card>
          <Button
            type="button"
            variant="link"
            size="sm"
            className="ml-auto flex"
            onClick={() => remove()}
          >
            {t("clearBasket")}
          </Button>
        </fieldset>
        <div role="status" className="mt-2 text-sm text-muted-foreground">
          {pending
            ? t("saving")
            : feedback?.tone === "error"
              ? t(feedback.message)
              : summary.priceChanged
                ? t("priceChanged")
                : null}
        </div>
      </div>
      <SheetFooter className="max-h-[60dvh] overflow-y-auto border-t">
        {summary.total && (
          <div aria-live="polite" className="mb-2 flex items-baseline justify-between gap-4">
            <div className="font-semibold">
              {t("savedTotal")}
              <p className="text-sm font-normal text-muted-foreground">{t("monthly")}</p>
            </div>
            <strong className="text-2xl tracking-tight tabular-nums">
              {formatMoney(summary.total, locale)}
            </strong>
          </div>
        )}
        {!summary.priceChanged && !readOnly && (
          <fieldset disabled={pending} className="min-w-0">
            <legend className="sr-only">{t("checkoutActions")}</legend>
            <CheckoutControls
              placement="drawer"
              scope={scope}
              basket={{ revision: basket.revision, populated: true }}
              submit={submit}
              navigate={navigate}
              onBusyChange={setCheckingOut}
            />
          </fieldset>
        )}
        <Link
          prefetch={false}
          href="/basket"
          onClick={close}
          className={buttonVariants({ variant: "link", size: "sm", className: "self-center" })}
        >
          {t("goBasket")}
        </Link>
      </SheetFooter>
    </>
  );
}
