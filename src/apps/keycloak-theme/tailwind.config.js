import preset from "@teck/styles/tailwind";
import animate from "tailwindcss-animate";

/** @type {import('tailwindcss').Config} */
export default {
  presets: [preset],
  content: [
    "./index.html",
    "./src/**/*.{js,ts,jsx,tsx}",
    "../../packages/ui/*.tsx",
    "!../../packages/ui/*.test.tsx",
  ],
  plugins: [animate],
};
