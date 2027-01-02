import { headers } from "next/headers";
import {
  type OrderSearchParams,
  readWorkQueueFormValues,
  readWorkQueueQuery,
} from "@/server/commerce/query";
import { adminCommerce } from "@/server/commerce/runtime";
import { MESSAGES } from "@/server/commerce/types";
import { requireStaff } from "@/server/require-staff";
import { WorkQueueView } from "../work-queue-view";

type WorkQueuePageProps = {
  searchParams: Promise<OrderSearchParams>;
};

export default async function WorkQueuePage({ searchParams }: WorkQueuePageProps) {
  await requireStaff();
  const params = await searchParams;
  const formValues = readWorkQueueFormValues(params);
  const query = readWorkQueueQuery(params);

  if (query.kind === "invalid") {
    return (
      <WorkQueueView result={{ kind: "invalid", message: query.message }} formValues={formValues} />
    );
  }
  if (query.kind === "cursorRejected") {
    return (
      <WorkQueueView
        result={{
          kind: "cursorRejected",
          message: MESSAGES.rejectedCursor,
          firstPageHref: query.firstPageHref,
        }}
        formValues={formValues}
      />
    );
  }

  const result = await adminCommerce().listWorkQueue(await headers(), {
    filter: query.filter,
    cursor: query.cursor,
  });
  return <WorkQueueView result={result} formValues={formValues} />;
}
