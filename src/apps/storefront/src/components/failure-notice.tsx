import { Notice } from "@teck/ui/blocks/notice";
import { useTranslations } from "next-intl";
import { TextLink } from "@/components/text-link";

export function FailureNotice({
  kind,
  actionHref = null,
  actionLabel = null,
}: {
  kind: "unauthorized" | "forbidden" | "not_found" | "conflict" | "unavailable" | "error";
  actionHref?: string | null;
  actionLabel?: string | null;
}) {
  const t = useTranslations();

  const message =
    kind === "forbidden"
      ? t("forbidden")
      : kind === "not_found"
        ? t("missing")
        : kind === "conflict"
          ? t("stale")
          : kind === "unavailable"
            ? t("unavailable")
            : t("failure");

  return (
    <Notice tone={kind === "not_found" ? "info" : "error"}>
      <span>{message}</span>
      {actionHref === null ? null : (
        <>
          {" "}
          <TextLink href={actionHref}>{actionLabel ?? t("retry")}</TextLink>
        </>
      )}
    </Notice>
  );
}
