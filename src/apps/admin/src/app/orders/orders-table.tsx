import { StatusBadge } from "@teck/ui/blocks/status-badge";
import {
  Table,
  TableBody,
  TableCaption,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@teck/ui/components/table";
import type { SharedMessages } from "@teck/ui/lib/preferences";
import { useTranslations } from "next-intl";
import type { OrderRow } from "@/server/commerce/types";

export function OrdersTable({ rows }: { rows: OrderRow[] }) {
  const t = useTranslations();
  const ui = t.raw("ui") as SharedMessages;
  return (
    <Table aria-label={ui.table.orders}>
      <TableCaption className="sr-only">{ui.table.orders}</TableCaption>
      <TableHeader>
        <TableRow>
          <TableHead scope="col">{ui.table.order}</TableHead>
          <TableHead scope="col">{t("productFamily")}</TableHead>
          <TableHead scope="col">{ui.table.tier}</TableHead>
          <TableHead scope="col">{ui.table.status}</TableHead>
          <TableHead scope="col" className="text-right">
            {ui.table.total}
          </TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {rows.length === 0 ? (
          <TableRow>
            <TableCell colSpan={5} className="h-16 text-center text-muted-foreground">
              {ui.table.empty}
            </TableCell>
          </TableRow>
        ) : (
          rows.map((row) => (
            <TableRow key={row.id}>
              <TableCell>
                <a
                  className="font-medium text-primary underline-offset-4 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
                  href={row.href}
                >
                  {row.id}
                </a>
              </TableCell>
              <TableCell>
                <span className="text-foreground">{row.family}</span>
              </TableCell>
              <TableCell>
                <span className="text-foreground">{row.tier}</span>
              </TableCell>
              <TableCell>
                <StatusBadge labels={ui.statuses} status={row.status} />
              </TableCell>
              <TableCell className="text-right">
                <span className="block tabular-nums text-foreground">{row.total}</span>
              </TableCell>
            </TableRow>
          ))
        )}
      </TableBody>
    </Table>
  );
}
