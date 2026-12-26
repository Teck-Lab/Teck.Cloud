import { headers } from "next/headers";
import { redirect } from "next/navigation";
import { getAuthSession } from "./auth";

export async function requireStaff() {
  if (!(await getAuthSession(await headers()))) redirect("/sign-in");
}
