import mermaid from '/node_modules/mermaid/dist/mermaid.esm.mjs';

mermaid.initialize({ layout: 'dagre', startOnLoad: false, theme: 'default' });

const topology = document.getElementById('traffic-topology');
const detailsContainer = document.getElementById('backend-route-details');
const fallbackCheckbox = document.getElementById('traffic-include-fallback');

function disposeRouteTooltips() {
    if (!window.bootstrap?.Tooltip) return;
    for (const label of topology.querySelectorAll('.backend-route')) {
        bootstrap.Tooltip.getInstance(label)?.dispose();
    }
}

function bindRouteTooltips() {
    for (const detail of detailsContainer.querySelectorAll('[data-backend-id]')) {
        const label = topology.querySelector(`.backend-route-${detail.dataset.backendId}`);
        if (!label) continue;
        label.setAttribute('tabindex', '0');
        label.setAttribute('title', detail.textContent);
        if (window.bootstrap?.Tooltip) {
            new bootstrap.Tooltip(label, {
                container: 'body',
                customClass: 'topology-tooltip',
                trigger: 'hover focus click',
                html: false
            });
        }
    }
}

await mermaid.run({ nodes: [topology] });
bindRouteTooltips();

const { startTrafficMonitor } = await import('./traffic-monitor.js');
const monitor = startTrafficMonitor(topology.querySelector('svg'));

if (fallbackCheckbox) {
    let desiredIncludeFallback = fallbackCheckbox.checked;
    let rendering = false;

    async function renderForState(includeFallback) {
        const url = new URL(location.href);
        if (includeFallback) url.searchParams.set('includeFallback', 'true');
        else url.searchParams.delete('includeFallback');

        try {
            const response = await fetch(url, { headers: { 'X-Requested-With': 'fetch' } });
            if (!response.ok || response.redirected) {
                location.assign(url);
                return;
            }
            const html = await response.text();
            const doc = new DOMParser().parseFromString(html, 'text/html');
            const nextTopology = doc.getElementById('traffic-topology');
            if (!nextTopology) {
                location.assign(url);
                return;
            }
            const nextDetails = doc.getElementById('backend-route-details');
            disposeRouteTooltips();
            if (nextDetails) {
                detailsContainer.replaceChildren(...nextDetails.childNodes);
            }
            topology.removeAttribute('data-processed');
            topology.textContent = nextTopology.textContent;
            await mermaid.run({ nodes: [topology] });
            bindRouteTooltips();
            const nextSvg = topology.querySelector('svg');
            if (nextSvg) monitor.setSvg(nextSvg);
            history.replaceState(null, '', url);
        } catch {
            location.assign(url);
        }
    }

    async function syncTopology() {
        if (rendering) return;
        rendering = true;
        try {
            while (true) {
                const target = desiredIncludeFallback;
                await renderForState(target);
                if (target === desiredIncludeFallback) break;
            }
        } finally {
            rendering = false;
        }
    }

    fallbackCheckbox.addEventListener('change', () => {
        desiredIncludeFallback = fallbackCheckbox.checked;
        void syncTopology();
    });
}
