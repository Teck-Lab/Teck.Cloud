import createNextIntlPlugin from "next-intl/plugin";

/** @type {import("next").NextConfig} */
const nextConfig = {
  allowedDevOrigins: process.env.TECK_PREVIEW_HOST ? [process.env.TECK_PREVIEW_HOST] : [],
  reactStrictMode: true,
  devIndicators: { position: "bottom-right" },
  transpilePackages: ["@teck/ui"],
};

export default createNextIntlPlugin("./src/i18n/request.ts")(nextConfig);
