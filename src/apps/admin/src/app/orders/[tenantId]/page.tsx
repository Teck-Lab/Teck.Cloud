import { headers } from "next/headers";
import { type OrderSearchParams, readReturnHref } from "@/server/commerce/query";
import { adminCommerce } from "@/server/commerce/runtime";
import { MESSAGES } from "@/server/commerce/types";
import { isUuid } from "@/server/commerce/validate";
import { requireStaff } from "@/server/require-staff";
import { WorkspaceView } from "../workspace-view";

type WorkspacePageProps = {
  params: Promise<{ tenantId: string }>;
  searchParams: Promise<OrderSearchParams>;
};

export default async function WorkspacePage({ params, searchParams }: WorkspacePageProps) {
  await requireStaff();
  const [{ tenantId }, search] = await Promise.all([params, searchParams]);
  const returnHref = readReturnHref(search);

  if (!isUuid(tenantId)) {
    return (
      <WorkspaceView
        result={{ kind: "invalid", message: MESSAGES.invalidTenant }}
        tenantId={tenantId}
        returnHref={returnHref}
      />
    );
  }

  const result = await adminCommerce().getWorkspace(await headers(), { tenantId });
  return <WorkspaceView result={result} tenantId={tenantId} returnHref={returnHref} />;
}
