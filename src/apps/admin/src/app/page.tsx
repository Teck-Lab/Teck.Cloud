import { requireStaff } from "@/server/require-staff";
import Dashboard from "./dashboard";

export default async function AdminHomePage() {
  await requireStaff();
  return <Dashboard />;
}
