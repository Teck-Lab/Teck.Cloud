type Translate = (key: "sharedMonthly" | "dedicatedMonthly" | "replica") => string;

export function offerName(id: string, name: string | null, t: Translate) {
  return id === "postgres-shared-monthly"
    ? t("sharedMonthly")
    : id === "postgres-dedicated-monthly"
      ? t("dedicatedMonthly")
      : (name ?? id);
}
export function addonName(code: string, name: string | null, t: Translate) {
  return code === "replicaReadAccess" ? t("replica") : (name ?? code);
}
