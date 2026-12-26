import { Notice } from "@teck/ui/blocks/notice";
import { useTranslations } from "next-intl";
import { MAX_EVIDENCE_REFERENCE_LENGTH, MAX_REASON_LENGTH } from "@/server/commerce/types";
import type { MutationState } from "./action-state";

export function MutationNotice({ state }: { state: MutationState }) {
  const t = useTranslations();

  if (state.status === "idle") return null;

  const message =
    "message" in state
      ? t(state.message, {
          limit:
            state.message === "reasonLimit" ? MAX_REASON_LENGTH : MAX_EVIDENCE_REFERENCE_LENGTH,
        })
      : null;
  if (state.status === "success") {
    return <Notice tone="info">{message}</Notice>;
  }

  if (state.status === "conflict") {
    const current = state.current;
    return (
      <Notice tone="error">
        <span>{message}</span>
        {current === null ? (
          <span className="mt-1 block">{t("reloadOrder")}</span>
        ) : (
          <span className="mt-1 block">
            {t("currentRevision")} {current.revision}
            {t("decisionValue")}{" "}
            {["pending", "approved", "rejected"].includes(current.approvalStatus)
              ? t(current.approvalStatus)
              : t("unknown")}
            {t("orderStatus")}{" "}
            {t.has("ui.statuses." + current.status)
              ? t("ui.statuses." + current.status)
              : t("unknown")}
            .
          </span>
        )}
      </Notice>
    );
  }

  if (state.status === "unauthorized") {
    return (
      <Notice tone="error">
        {t("expired")}{" "}
        <a className="underline" href="/sign-in">
          {t("signInAgain")}
        </a>{" "}
        {t("beforeRetry")}
      </Notice>
    );
  }

  if (state.status === "forbidden") {
    return <Notice tone="error">{t("cannotRecord")}</Notice>;
  }

  if (state.status === "unavailable") {
    return <Notice tone="error">{t("unavailable")}</Notice>;
  }

  return <Notice tone="error">{message}</Notice>;
}
