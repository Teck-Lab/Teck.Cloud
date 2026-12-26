import { Badge, type BadgeProps } from "../components/badge";

interface StatusDescriptor {
  label: string;
  variant: NonNullable<BadgeProps["variant"]>;
}

const statuses: Readonly<Record<string, StatusDescriptor>> = {
  pendingPayment: { label: "Payment pending", variant: "secondary" },
  pendingApproval: { label: "Approval pending", variant: "secondary" },
  pendingReadiness: { label: "Readiness pending", variant: "secondary" },
  active: { label: "Active", variant: "default" },
  rejected: { label: "Rejected", variant: "destructive-subtle" },
  failed: { label: "Failed", variant: "destructive-subtle" },
};

export interface StatusBadgeProps {
  status: string;
  labels?: import("../lib/preferences").SharedMessages["statuses"];
  className?: string;
}

export function StatusBadge({ status, className, labels }: StatusBadgeProps) {
  const known = Object.hasOwn(statuses, status) ? statuses[status] : undefined;
  const descriptor: StatusDescriptor = known ?? { label: "Unknown", variant: "outline" };
  return (
    <Badge className={className} variant={descriptor.variant}>
      {labels ? (known ? labels[status as keyof typeof labels] : labels.unknown) : descriptor.label}
    </Badge>
  );
}
