(() => {
    const root = document.documentElement;
    const toggle = document.getElementById("theme");
    function applyTheme(theme) {
        root.dataset.bsTheme = theme;
        toggle.setAttribute("aria-pressed", String(theme === "dark"));
    }
    applyTheme(localStorage.getItem("backup-theme") === "dark" ? "dark" : "light");
    toggle.addEventListener("click", () => {
        const theme = root.dataset.bsTheme === "dark" ? "light" : "dark";
        applyTheme(theme);
        localStorage.setItem("backup-theme", theme);
    });
})();
