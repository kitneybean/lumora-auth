// Small site behaviours without inline handlers (the Content-Security-Policy forbids them).
(() => {
    function setNav(open) {
        const nav = document.getElementById("lm-topnav");
        const button = document.querySelector("[data-nav-toggle]");
        if (!nav || !button) return;
        nav.classList.toggle("open", open);
        button.setAttribute("aria-expanded", String(open));
    }

    document.addEventListener("keydown", (e) => {
        if (e.key !== "Escape" || !document.getElementById("lm-topnav")?.classList.contains("open")) return;
        setNav(false);
        document.querySelector("[data-nav-toggle]")?.focus();
    });

    document.addEventListener("click", (e) => {
        const target = e.target;
        if (!(target instanceof Element)) return;

        if (target.closest("[data-skip-link]")) {
            e.preventDefault();
            const main = document.getElementById("main-content");
            main?.focus({ preventScroll: true });
            main?.scrollIntoView({ block: "start" });
            return;
        }

        // Mobile menu: the burger opens it, picking an item closes it.
        if (target.closest("[data-nav-toggle]")) {
            const open = !document.getElementById("lm-topnav")?.classList.contains("open");
            setNav(open);
            if (open && e.detail === 0) document.querySelector("#lm-topnav a")?.focus();
            return;
        }
        if (target.closest("[data-nav-close] a")) {
            setNav(false);
        }

        // Copy buttons: <button data-copy="text">.
        const copy = target.closest("[data-copy]");
        if (copy) {
            navigator.clipboard?.writeText(copy.getAttribute("data-copy") || "").then(() => {
                copy.classList.add("copied");
                setTimeout(() => copy.classList.remove("copied"), 1400);
            });
        }
    });

    // "Download" button: point it at the build for the visitor's system.
    function detectOs() {
        const p = (navigator.userAgentData?.platform || navigator.platform || navigator.userAgent || "").toLowerCase();
        if (p.includes("win")) return "windows";
        if (p.includes("mac")) return "macos";
        if (p.includes("linux") && !/android/i.test(navigator.userAgent)) return "linux";
        return null;
    }

    function pickDownload() {
        const os = detectOs();
        const button = document.querySelector("[data-os-download]");
        if (!os) return;
        const links = [...document.querySelectorAll(`[data-os="${os}"]`)];
        if (links.length === 0) return;
        // Apple Silicon is the common Mac today; Intel stays one click away.
        const best = links.find(a => /silicon/i.test(a.dataset.osName || "")) || links[0];
        best.classList.replace("btn-outline-secondary", "btn-primary");
        if (button) {
            button.setAttribute("href", best.getAttribute("href"));
            const label = button.querySelector("[data-os-label]");
            if (label) label.textContent = `Скачать для ${best.dataset.osName}`;
        }
    }

    function focusInvalidField() {
        const invalid = document.querySelector('[aria-invalid="true"]');
        if (!(invalid instanceof HTMLElement)) return;
        const active = document.activeElement;
        if (active !== document.body && active?.tagName !== "H1") return;
        invalid.focus({ preventScroll: true });
    }

    // The download links arrive with streaming rendering, so wait for them.
    function init() {
        focusInvalidField();
        pickDownload();
        const section = document.getElementById("download");
        if (section && !section.dataset.watched) {
            section.dataset.watched = "1";
            new MutationObserver(pickDownload).observe(section, { childList: true, subtree: true });
        }
    }

    // Live consoles: keep following new lines unless the admin scrolled up to read.
    const following = new WeakMap();
    new MutationObserver(() => {
        document.querySelectorAll("[data-autoscroll]").forEach((el) => {
            if (!following.has(el)) {
                following.set(el, true);
                el.addEventListener("scroll", () => following.set(el, el.scrollHeight - el.scrollTop - el.clientHeight < 40));
                el.scrollTop = el.scrollHeight;
            } else if (following.get(el)) {
                el.scrollTop = el.scrollHeight;
            }
        });
    }).observe(document.body, { childList: true, subtree: true });

    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", init);
    else init();
    window.Blazor?.addEventListener?.("enhancedload", init);
})();
