import createNextIntlPlugin from "next-intl/plugin";

/** @type {import("next").NextConfig} */
const nextConfig = {
  reactStrictMode: true,
  devIndicators: { position: "bottom-right" },
  transpilePackages: ["@teck/ui"],
};

export default createNextIntlPlugin("./src/i18n/request.ts")(nextConfig);
