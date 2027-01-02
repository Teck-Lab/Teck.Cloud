import { Button } from "@teck/ui/components/button";
import { Field } from "@teck/ui/components/field";
import { Input } from "@teck/ui/components/input";
import { useTranslations } from "next-intl";

type TenantFormProps = {
  action: "/orders" | "/offers";
  defaultValue: string;
  invalid?: boolean;
};

export function TenantForm({ action, defaultValue, invalid }: TenantFormProps) {
  const t = useTranslations();
  return (
    <form
      action={action}
      method="get"
      className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4 sm:flex-row sm:items-end"
    >
      <div className="min-w-0 flex-1">
        <Field label={t("tenantUuid")} htmlFor="tenant-id">
          <Input
            id="tenant-id"
            name="tenantId"
            defaultValue={defaultValue}
            required
            autoComplete="off"
            spellCheck={false}
            placeholder="00000000-0000-0000-0000-000000000000"
            aria-invalid={invalid === true}
            aria-describedby="tenant-id-help"
          />
        </Field>
        <p id="tenant-id-help" className="mt-1 text-xs text-muted-foreground">
          {t("tenantHelp")}
        </p>
      </div>
      <div className="flex items-center gap-2">
        <Button type="submit">{t("openTenant")}</Button>
        {defaultValue.length > 0 ? (
          <a className="text-sm text-muted-foreground underline" href={action}>
            {t("clear")}
          </a>
        ) : null}
      </div>
    </form>
  );
}
