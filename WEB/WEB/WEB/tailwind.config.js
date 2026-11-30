/** @type {import('tailwindcss').Config} */
module.exports = {
  darkMode: "class",
  content: [
    "./Pages/**/*.cshtml",
    "./Services/**/*.cs"
  ],
  theme: {
    extend: {
      colors: {
        "primary": "#566342",
        "primary-dark": "#33401f",
        "primary-container": "#a3b18a",
        "primary-fixed": "#dae8be",
        "primary-fixed-dim": "#becca3",
        "on-primary": "#ffffff",
        "on-primary-fixed": "#141f05",
        "on-primary-fixed-variant": "#3f4b2c",
        "on-primary-container": "#384425",
        "secondary": "#45664b",
        "secondary-container": "#c4e9c7",
        "secondary-fixed": "#c7ecca",
        "secondary-fixed-dim": "#abd0af",
        "on-secondary": "#ffffff",
        "on-secondary-fixed": "#02210c",
        "on-secondary-fixed-variant": "#2e4e35",
        "on-secondary-container": "#4a6a4f",
        "tertiary": "#406840",
        "tertiary-container": "#8bb788",
        "tertiary-fixed": "#c1eebc",
        "tertiary-fixed-dim": "#a5d2a2",
        "on-tertiary": "#ffffff",
        "on-tertiary-fixed": "#002106",
        "on-tertiary-fixed-variant": "#284f2a",
        "on-tertiary-container": "#214824",
        "surface": "#f9f9fb",
        "surface-dim": "#d9dadc",
        "surface-bright": "#f9f9fb",
        "surface-container-lowest": "#ffffff",
        "surface-container-low": "#f3f3f6",
        "surface-container": "#edeef0",
        "surface-container-high": "#e8e8ea",
        "surface-container-highest": "#e2e2e5",
        "on-surface": "#1a1c1e",
        "on-surface-variant": "#45483f",
        "outline": "#76786e",
        "outline-variant": "#c6c8bb",
        "error": "#ba1a1a",
        "error-container": "#ffdad6",
        "on-error": "#ffffff",
        "on-error-container": "#93000a",
        "background": "#f9f9fb",
        "on-background": "#1a1c1e"
      },
      fontFamily: {
        "headline": ["Plus Jakarta Sans", "sans-serif"],
        "body": ["Inter", "sans-serif"]
      },
      boxShadow: {
        "2xs": "0 1px 1px 0 rgb(0 0 0 / 0.03)",
        "xs": "0 1px 2px 0 rgb(0 0 0 / 0.05)"
      }
    }
  },
  plugins: [
    require("@tailwindcss/forms"),
    require("@tailwindcss/container-queries")
  ]
};
