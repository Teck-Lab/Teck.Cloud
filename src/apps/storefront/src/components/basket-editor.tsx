"use client";

import { Notice } from "@teck/ui/blocks/notice";
import { Badge } from "@teck/ui/components/badge";
import { Button } from "@teck/ui/components/button";
import { useLocale, useTranslations } from "next-intl";
import { type FormEvent, useCallback, useEffect, useRef, useState } from "react";
import { useBasketStore } from "@/commerce/basket-store";
import { addonName, offerName } from "@/commerce/catalog-labels";
import type {
  BasketActionResult,
  BasketSubmission,
  BasketView,
  OfferView,
} from "@/commerce/contracts";
import { formatMoney } from "@/commerce/contracts";
import { TextLink } from "@/components/text-link";

export type BasketSave = (input: BasketSubmission) => Promise<BasketActionResult>;

export type BasketFeedback = {
  tone: "info" | "error";
  message: string;
  href?: string;
  linkLabel?: string;
};

export interface BasketAuthority {
  basket: BasketView;
  pending: boolean;
  readOnly: boolean;
  feedback: BasketFeedback | null;
  saveSelection: (input: BasketSubmission) => Promise<BasketActionResult | null>;
  clearFeedback: () => void;
}

/**
 * Single client owner of the gateway-authoritative basket. The editor,
 * checkout eligibility and set-aside all read this view. Only a successful
 * save replaces it, and a same-page server snapshot is adopted only when it is
 * newer than what this client already observed, so late renders can never
 * overwrite a confirmed revision with stale optimistic data.
 */
export function useBasketAuthority({
  basket: snapshot,
  save,
  refreshHref,
}: {
  basket: BasketView;
  save: BasketSave;
  refreshHref: string;
}): BasketAuthority {
  const { basket: confirmed, confirm } = useBasketStore();
  const initial = confirmed && confirmed.revision > snapshot.revision ? confirmed : snapshot;
  const [basket, setBasket] = useState(initial);
  useEffect(() => {
    confirm(basket);
  }, [confirm, basket]);
  const [pending, setPending] = useState(false);
  const [readOnly, setReadOnly] = useState(false);
  const [feedback, setFeedback] = useState<BasketFeedback | null>(null);
  const basketRef = useRef<BasketView>(initial);
  const pendingRef = useRef(false);
  const deferredSnapshot = useRef<BasketView | null>(null);

  const adoptSnapshot = useCallback((next: BasketView) => {
    if (next.revision <= basketRef.current.revision) {
      return;
    }
    basketRef.current = next;
    setBasket(next);
    setReadOnly(false);
    setFeedback(null);
  }, []);

  useEffect(() => {
    if (pendingRef.current) {
      deferredSnapshot.current = initial;
      return;
    }
    adoptSnapshot(initial);
  }, [initial, adoptSnapshot]);

  const showFailure = useCallback(
    (status: number, code?: string) => {
      if (status === 401) {
        setReadOnly(true);
        setFeedback({
          tone: "error",
          message: "basketExpired",
          href: "/sign-in",
          linkLabel: "signIn",
        });
        return;
      }
      if (status === 403) {
        setReadOnly(true);
        setFeedback({
          tone: "error",
          message: "basketForbidden",
        });
        return;
      }
      if (status === 409) {
        setReadOnly(true);
        setFeedback({
          tone: "error",
          message: code === "idempotency_conflict" ? "basketConflict" : "basketStale",
          href: refreshHref,
          linkLabel: "refresh",
        });
        return;
      }
      if (status === 422) {
        setReadOnly(true);
        setFeedback({
          tone: "error",
          message: "optionUnavailable",
          href: refreshHref,
          linkLabel: "refresh",
        });
        return;
      }
      if (status === 400) {
        setFeedback({
          tone: "error",
          message: "invalidSelection",
        });
        return;
      }
      if (status === 503) {
        setFeedback({
          tone: "error",
          message: "serviceUnavailable",
        });
        return;
      }
      setFeedback({
        tone: "error",
        message: "basketRefresh",
        href: refreshHref,
        linkLabel: "refresh",
      });
    },
    [refreshHref],
  );

  const clearFeedback = useCallback(() => {
    setFeedback(null);
  }, []);

  const saveSelection = useCallback(
    async (input: BasketSubmission): Promise<BasketActionResult | null> => {
      if (pendingRef.current) {
        return null;
      }
      pendingRef.current = true;
      setPending(true);
      setFeedback(null);
      try {
        const result = await save(input);
        if ("basket" in result) {
          const saved = result.basket;
          basketRef.current = saved;
          setBasket(saved);
          confirm(saved);
          setFeedback({
            tone: "info",
            message: "basketSaved",
          });
          return result;
        }
        showFailure(result.status, result.code);
        return result;
      } catch {
        setFeedback({
          tone: "error",
          message: "basketFailed",
        });
        return null;
      } finally {
        pendingRef.current = false;
        setPending(false);
        const deferred = deferredSnapshot.current;
        deferredSnapshot.current = null;
        if (deferred !== null) {
          adoptSnapshot(deferred);
        }
      }
    },
    [adoptSnapshot, confirm, save, showFailure],
  );

  return { basket, pending, readOnly, feedback, saveSelection, clearFeedback };
}

export function BasketEditorView({
  catalog,
  scope,
  authority,
}: {
  catalog: OfferView[];
  scope: string;
  authority: BasketAuthority;
}) {
  const t = useTranslations();
  const locale = useLocale();

  const { basket, pending, readOnly, feedback } = authority;
  const [offerId, setOfferId] = useState<string | null>(
    basket.selection?.offerId ?? catalog[0]?.offerId ?? null,
  );
  const [addOnCodes, setAddOnCodes] = useState<string[]>(basket.selection?.addOnCodes ?? []);
  const appliedRevision = useRef(basket.revision);

  useEffect(() => {
    if (appliedRevision.current === basket.revision) {
      return;
    }
    appliedRevision.current = basket.revision;
    if (basket.selection !== null) {
      setOfferId(basket.selection.offerId);
      setAddOnCodes([...basket.selection.addOnCodes]);
      return;
    }
    setAddOnCodes([]);
    setOfferId((current) =>
      current !== null && catalog.some((offer) => offer.offerId === current)
        ? current
        : (catalog[0]?.offerId ?? null),
    );
  }, [basket, catalog]);

  const selectedOffer = catalog.find((offer) => offer.offerId === offerId) ?? null;
  const eligibleAddOns = selectedOffer?.addOns ?? [];
  const eligibleCodes = new Set(eligibleAddOns.map((addOn) => addOn.code));
  const visibleAddOnCodes = addOnCodes.filter((code) => eligibleCodes.has(code));
  const hasUnavailableAddOns = addOnCodes.length !== visibleAddOnCodes.length;
  const disabled = pending || readOnly;

  function chooseOffer(nextOfferId: string) {
    const offer = catalog.find((candidate) => candidate.offerId === nextOfferId);
    const allowed = new Set(offer?.addOns.map((addOn) => addOn.code) ?? []);
    setOfferId(nextOfferId);
    setAddOnCodes((current) => current.filter((code) => allowed.has(code)));
    authority.clearFeedback();
  }

  function toggleAddOn(code: string, checked: boolean) {
    setAddOnCodes((current) => {
      if (checked) {
        return current.includes(code) ? current : [...current, code];
      }
      return current.filter((candidate) => candidate !== code);
    });
    authority.clearFeedback();
  }

  function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (disabled || offerId === null) {
      return;
    }
    void authority.saveSelection({
      scope,
      selection: { offerId, addOnCodes: visibleAddOnCodes },
      expectedRevision: basket.revision,
    });
  }

  function handleClear() {
    if (disabled || basket.selection === null) {
      return;
    }
    void authority.saveSelection({ scope, selection: null, expectedRevision: basket.revision });
  }

  return (
    <section aria-labelledby="basket-editor-heading" className="space-y-4">
      <div className="rounded-lg border border-border bg-card p-4 shadow-sm sm:p-5">
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <h2 id="basket-editor-heading" className="text-base font-semibold text-card-foreground">
            {t("planSelection")}
          </h2>
          <p className="text-sm text-muted-foreground">
            {t("savedTotal")}{" "}
            <span className="font-medium text-foreground">
              {basket.total ? formatMoney(basket.total, locale) : t("notSet")}
            </span>{" "}
            {t("version")} {basket.revision}
          </p>
        </div>

        <form className="mt-4 space-y-5" onSubmit={handleSubmit} aria-busy={pending}>
          <fieldset disabled={disabled}>
            <legend className="text-sm font-medium text-foreground">{t("databaseTier")}</legend>
            {catalog.length === 0 ? (
              <p className="mt-2 text-sm text-muted-foreground">{t("noPlans")}</p>
            ) : (
              <div className="mt-2 grid gap-2 sm:grid-cols-2">
                {catalog.map((offer) => {
                  const checked = offer.offerId === offerId;
                  return (
                    <label
                      key={offer.offerId}
                      className={`flex cursor-pointer items-start gap-3 rounded-md border p-3 transition-colors focus-within:ring-2 focus-within:ring-ring focus-within:ring-offset-2 ${
                        checked
                          ? "border-primary bg-accent text-accent-foreground"
                          : "border-border bg-background hover:bg-accent"
                      }`}
                    >
                      <input
                        type="radio"
                        name="offer"
                        value={offer.offerId}
                        checked={checked}
                        onChange={() => chooseOffer(offer.offerId)}
                        className="mt-1 h-4 w-4 shrink-0 border-input text-primary focus-visible:outline-none"
                      />
                      <span className="min-w-0 flex-1">
                        <span className="flex flex-wrap items-center gap-2">
                          <span className="text-sm font-medium">
                            {offerName(offer.offerId, offer.displayName, t)}
                          </span>
                          <Badge>
                            {t(
                              offer.tier === "shared" || offer.tier === "dedicated"
                                ? offer.tier
                                : "other",
                            )}
                          </Badge>
                        </span>
                        <span className="mt-1 block text-sm text-muted-foreground">
                          {formatMoney(offer.basePrice, locale)} {t("monthly")}
                        </span>
                      </span>
                    </label>
                  );
                })}
              </div>
            )}
          </fieldset>

          {selectedOffer !== null && eligibleAddOns.length > 0 ? (
            <fieldset disabled={disabled}>
              <legend className="text-sm font-medium text-foreground">
                {t("addonsFor")} {offerName(selectedOffer.offerId, selectedOffer.displayName, t)}
              </legend>
              <div className="mt-2 grid gap-2 sm:grid-cols-2">
                {eligibleAddOns.map((addOn) => {
                  const checked = visibleAddOnCodes.includes(addOn.code);
                  return (
                    <label
                      key={addOn.code}
                      className="flex cursor-pointer items-start gap-3 rounded-md border border-border bg-background p-3 hover:bg-accent focus-within:ring-2 focus-within:ring-ring focus-within:ring-offset-2"
                    >
                      <input
                        type="checkbox"
                        checked={checked}
                        onChange={(event) => toggleAddOn(addOn.code, event.target.checked)}
                        className="mt-0.5 h-4 w-4 shrink-0 rounded border-input text-primary focus-visible:outline-none"
                      />
                      <span className="min-w-0 flex-1">
                        <span className="block text-sm font-medium">
                          {addonName(addOn.code, addOn.displayName, t)}
                        </span>
                        <span className="mt-1 block text-sm text-muted-foreground">
                          {formatMoney(addOn.price, locale)} {t("monthly")}
                        </span>
                      </span>
                    </label>
                  );
                })}
              </div>
            </fieldset>
          ) : null}

          {hasUnavailableAddOns ? (
            <p className="text-sm text-muted-foreground">{t("addonsRemoved")}</p>
          ) : null}

          <div className="flex flex-wrap items-center gap-2">
            <Button type="submit" disabled={disabled || offerId === null}>
              {t("save")}
            </Button>
            <Button
              type="button"
              onClick={handleClear}
              disabled={disabled || basket.selection === null}
            >
              {t("clearBasket")}
            </Button>
          </div>
        </form>

        <div aria-live="polite" className="mt-4">
          {feedback === null ? null : (
            <Notice tone={feedback.tone}>
              <span>
                {feedback.message === "basketSaved"
                  ? t("basketSaved", { total: formatMoney(basket.total, locale) })
                  : t(feedback.message)}
              </span>
              {feedback.href === undefined ? null : (
                <>
                  {" "}
                  <TextLink href={feedback.href}>{t(feedback.linkLabel ?? "continue")}</TextLink>
                </>
              )}
            </Notice>
          )}
        </div>
      </div>
    </section>
  );
}

export function BasketEditor({
  catalog,
  basket,
  scope,
  save,
  refreshHref,
}: {
  catalog: OfferView[];
  basket: BasketView;
  scope: string;
  save: BasketSave;
  refreshHref: string;
}) {
  const authority = useBasketAuthority({ basket, save, refreshHref });
  return <BasketEditorView catalog={catalog} scope={scope} authority={authority} />;
}
