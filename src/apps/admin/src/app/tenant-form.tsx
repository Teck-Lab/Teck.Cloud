import { Button } from "@teck/ui/components/button";
import { Field } from "@teck/ui/components/field";
import { Input } from "@teck/ui/components/input";
import { Select } from "@teck/ui/components/select";
import { useTranslations } from "next-intl";

type TenantFormProps = {
  action: "/orders" | "/offers";
  defaultValue: string;
  invalid?: boolean;
};

export function TenantForm({ action, defaultValue, invalid }: TenantFormProps) {
  const t = useTranslations();
  const configured = process.env.COMMERCE_ADMIN_TENANTS;
  const tenants: Record<string, string> | null = configured
    ? (JSON.parse(configured) as Record<string, string>)
    : null;
  return (
    <form
      action={action}
      method="get"
      className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4 sm:flex-row sm:items-end"
    >
      <div className="min-w-0 flex-1">
        <Field label={tenants ? t("tenant") : t("tenantUuid")} htmlFor="tenant-id">
          {tenants ? (
            <Select
              key={defaultValue}
              id="tenant-id"
              name="tenantId"
              required
              defaultValue={defaultValue || undefined}
              placeholder={t("chooseTenant")}
              options={Object.entries(tenants).map(([label, value]) => ({ label, value }))}
            />
          ) : (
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
          )}
        </Field>
        {!tenants && (
          <p id="tenant-id-help" className="mt-1 text-xs text-muted-foreground">
            {t("tenantHelp")}
          </p>
        )}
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
