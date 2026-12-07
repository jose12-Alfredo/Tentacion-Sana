window.tentacionSana = {
    prefersReducedMotion: () => window.matchMedia('(prefers-reduced-motion: reduce)').matches,
    scrollToElement: id => document.getElementById(id)?.scrollIntoView({ behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth', block: 'start' }),
    downloadStream: async (fileName, contentType, contentStreamReference) => {
        const arrayBuffer = await contentStreamReference.arrayBuffer();
        const url = URL.createObjectURL(new Blob([arrayBuffer], { type: contentType }));
        try {
            const link = document.createElement('a');
            link.download = fileName;
            link.href = url;
            document.body.appendChild(link);
            link.click();
            link.remove();
        } finally {
            window.setTimeout(() => URL.revokeObjectURL(url), 1000);
        }
    }
};

document.addEventListener('components-reconnect-state-changed', event => {
    if (event.detail?.state !== 'rejected') return;

    // Render replaced the server process and the old Blazor circuit no longer exists.
    // Reloading creates a new circuit instead of leaving a visible but inert page.
    window.location.reload();
});

document.addEventListener('click', event => {
    if (!(event.target instanceof Element)) return;

    if (event.target.closest('.admin-navigation nav a')) {
        const menu = document.getElementById('admin-menu-toggle');
        if (menu instanceof HTMLInputElement) menu.checked = false;
    }

    const toggle = event.target.closest('[data-password-toggle]');
    if (!toggle) return;

    const inputId = toggle.getAttribute('aria-controls');
    const input = inputId ? document.getElementById(inputId) : null;
    if (!(input instanceof HTMLInputElement)) return;

    const shouldShow = input.type === 'password';
    input.type = shouldShow ? 'text' : 'password';
    toggle.setAttribute('aria-pressed', shouldShow.toString());
    toggle.setAttribute('aria-label', shouldShow ? 'Ocultar contraseña' : 'Mostrar contraseña');
    input.focus({ preventScroll: true });
});

document.addEventListener('keydown', event => {
    if (event.key !== 'Escape') return;
    const menu = document.getElementById('admin-menu-toggle');
    if (menu instanceof HTMLInputElement && menu.checked) {
        menu.checked = false;
        menu.focus();
    }
});

document.addEventListener('submit', event => {
    if (!(event.target instanceof HTMLFormElement) || !event.target.matches('[data-login-form]')) return;

    const form = event.target;
    if (form.dataset.submitting === 'true') {
        event.preventDefault();
        return;
    }

    form.dataset.submitting = 'true';
    form.setAttribute('aria-busy', 'true');
    const submitButton = form.querySelector('[data-login-submit]');
    if (submitButton instanceof HTMLButtonElement) submitButton.disabled = true;
});

window.addEventListener('pageshow', () => {
    document.querySelectorAll('[data-login-form]').forEach(form => {
        form.removeAttribute('data-submitting');
        form.removeAttribute('aria-busy');
        const submitButton = form.querySelector('[data-login-submit]');
        if (submitButton instanceof HTMLButtonElement) submitButton.disabled = false;
    });
});

// Avisos flotantes de confirmación. Cualquier mensaje marcado con data-toast="success" o data-toast="error"
// se muestra también como aviso abajo de la pantalla, para que se vea aunque el mensaje original quede fuera
// de la vista (por ejemplo, al guardar un formulario largo en el celular).
(() => {
    const shown = new WeakMap();

    const container = () => {
        let box = document.getElementById('app-toasts');
        if (!box) {
            box = document.createElement('div');
            box.id = 'app-toasts';
            box.className = 'app-toasts';
            box.setAttribute('aria-live', 'polite');
            document.body.appendChild(box);
        }
        return box;
    };

    const toast = (message, kind = 'success') => {
        const text = (message ?? '').toString().trim();
        if (!text) return;
        const item = document.createElement('div');
        item.className = `app-toast ${kind === 'error' ? 'error' : 'success'}`;
        item.setAttribute('role', kind === 'error' ? 'alert' : 'status');
        const icon = document.createElement('span');
        icon.className = 'app-toast-icon';
        icon.setAttribute('aria-hidden', 'true');
        icon.textContent = kind === 'error' ? '!' : '✓';
        const body = document.createElement('p');
        body.textContent = text;
        const close = document.createElement('button');
        close.type = 'button';
        close.className = 'app-toast-close';
        close.setAttribute('aria-label', 'Cerrar aviso');
        close.textContent = '×';
        const remove = () => { item.classList.add('leaving'); window.setTimeout(() => item.remove(), 250); };
        close.addEventListener('click', remove);
        item.append(icon, body, close);
        const box = container();
        while (box.children.length >= 3) box.firstElementChild.remove();
        box.appendChild(item);
        window.setTimeout(remove, kind === 'error' ? 9000 : 5000);
    };

    window.tentacionSana.toast = toast;

    const announce = element => {
        const text = element.textContent.replace(/\s+/g, ' ').trim();
        if (!text || shown.get(element) === text) return;
        shown.set(element, text);
        toast(text, element.getAttribute('data-toast'));
    };

    const start = () => {
        new MutationObserver(mutations => {
            const pending = new Set();
            for (const mutation of mutations) {
                const node = mutation.target.nodeType === Node.ELEMENT_NODE ? mutation.target : mutation.target.parentElement;
                const owner = node?.closest?.('[data-toast]');
                if (owner) pending.add(owner);
                for (const added of mutation.addedNodes) {
                    if (added.nodeType !== Node.ELEMENT_NODE) continue;
                    if (added.matches('[data-toast]')) pending.add(added);
                    added.querySelectorAll('[data-toast]').forEach(x => pending.add(x));
                }
            }
            pending.forEach(announce);
        }).observe(document.body, { childList: true, subtree: true, characterData: true });
    };

    if (document.body) start(); else document.addEventListener('DOMContentLoaded', start);
})();
