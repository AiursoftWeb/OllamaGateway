(() => {
    const pad = value => String(value).padStart(2, '0');
    const formatLocal = date =>
        `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;

    const locRoot = document.getElementById('api-keys-loc') || document.getElementById('api-key-copy-loc');
    const getLoc = (key, fallback) => locRoot?.querySelector(`[data-key="${key}"]`)?.textContent || fallback;

    // Index page: live search, status filter, clickable column header sorting, and auto pagination (> 50).
    const table = document.getElementById('api-keys-table');
    if (table) {
        const tbody = table.querySelector('tbody');
        const rows = Array.from(tbody.querySelectorAll('tr[data-key-row]'));
        const searchInput = document.getElementById('api-keys-search');
        const sortSelect = document.getElementById('api-keys-sort');
        const filterButtons = Array.from(document.querySelectorAll('[data-key-filter]'));
        const sortHeaders = Array.from(table.querySelectorAll('thead th[data-sort-key]'));
        const emptyRow = document.getElementById('api-keys-empty-filter');
        const clearBtn = document.getElementById('api-keys-clear-filters');
        const countBadge = document.getElementById('api-keys-visible-count');
        const paginationBar = document.getElementById('api-keys-pagination');
        const pageInfo = document.getElementById('api-keys-page-info');
        const pageList = document.getElementById('api-keys-page-list');

        const pageSize = Math.max(1, Number(table.getAttribute('data-page-size') || '50'));
        let activeFilter = 'all';
        let sortKey = 'created';
        let sortDir = 'desc';
        let currentPage = 1;

        const getSortType = key => {
            const header = sortHeaders.find(th => th.getAttribute('data-sort-key') === key);
            return header?.getAttribute('data-sort-type') || 'number';
        };

        const compareRows = (a, b) => {
            const type = getSortType(sortKey);
            let cmp;
            if (type === 'text') {
                const va = (a.getAttribute(`data-${sortKey}`) || '').trim();
                const vb = (b.getAttribute(`data-${sortKey}`) || '').trim();
                cmp = va.localeCompare(vb, undefined, { numeric: true, sensitivity: 'base' });
            } else {
                const va = Number(a.getAttribute(`data-${sortKey}`) || '0');
                const vb = Number(b.getAttribute(`data-${sortKey}`) || '0');
                cmp = va - vb;
            }
            if (cmp !== 0) {
                return sortDir === 'asc' ? cmp : -cmp;
            }
            return Number(b.getAttribute('data-created') || '0') - Number(a.getAttribute('data-created') || '0');
        };

        const syncSortSelect = () => {
            if (!sortSelect) return;
            const preset = `${sortKey}-${sortDir}`;
            const hasOption = Array.from(sortSelect.options).some(opt => opt.value === preset);
            if (hasOption) {
                sortSelect.value = preset;
            } else if (Array.from(sortSelect.options).some(opt => opt.value === 'custom')) {
                sortSelect.value = 'custom';
            }
        };

        const updateHeaderIndicators = () => {
            sortHeaders.forEach(th => {
                const key = th.getAttribute('data-sort-key');
                const isActive = key === sortKey;
                th.setAttribute('aria-sort', isActive ? (sortDir === 'asc' ? 'ascending' : 'descending') : 'none');
                const indicator = th.querySelector('[data-sort-indicator]');
                if (indicator) {
                    indicator.textContent = isActive ? (sortDir === 'asc' ? '\u2191' : '\u2193') : '\u2195';
                    indicator.classList.toggle('text-primary', isActive);
                    indicator.classList.toggle('text-muted', !isActive);
                }
            });
        };

        const buildPageNumbers = (page, totalPages) => {
            if (totalPages <= 7) {
                return Array.from({ length: totalPages }, (_, i) => i + 1);
            }
            const pages = [1];
            const start = Math.max(2, page - 1);
            const end = Math.min(totalPages - 1, page + 1);
            if (start > 2) pages.push('...');
            for (let p = start; p <= end; p++) pages.push(p);
            if (end < totalPages - 1) pages.push('...');
            pages.push(totalPages);
            return pages;
        };

        const renderPagination = (total, start, end) => {
            if (!paginationBar || !pageInfo || !pageList) return;
            if (total <= pageSize) {
                paginationBar.classList.add('d-none');
                paginationBar.classList.remove('d-flex');
                paginationBar.hidden = true;
                pageList.textContent = '';
                return;
            }

            const totalPages = Math.ceil(total / pageSize);
            paginationBar.classList.remove('d-none');
            paginationBar.classList.add('d-flex');
            paginationBar.hidden = false;
            const template = getLoc('showing', 'Showing {0}-{1} of {2}');
            pageInfo.textContent = template
                .replace('{0}', String(start + 1))
                .replace('{1}', String(end))
                .replace('{2}', String(total));

            pageList.textContent = '';

            const addItem = (label, targetPage, disabled, active, isEllipsis = false) => {
                const li = document.createElement('li');
                li.className = 'page-item';
                if (disabled) li.classList.add('disabled');
                if (active) li.classList.add('active');

                if (isEllipsis) {
                    const span = document.createElement('span');
                    span.className = 'page-link';
                    span.textContent = label;
                    li.appendChild(span);
                } else {
                    const btn = document.createElement('button');
                    btn.type = 'button';
                    btn.className = 'page-link';
                    btn.textContent = label;
                    if (disabled) btn.disabled = true;
                    if (active) btn.setAttribute('aria-current', 'page');
                    btn.addEventListener('click', () => {
                        if (disabled || active) return;
                        currentPage = targetPage;
                        apply();
                    });
                    li.appendChild(btn);
                }
                pageList.appendChild(li);
            };

            addItem(getLoc('previous', 'Previous'), currentPage - 1, currentPage <= 1, false);
            for (const item of buildPageNumbers(currentPage, totalPages)) {
                if (item === '...') {
                    addItem('\u2026', currentPage, true, false, true);
                } else {
                    addItem(String(item), item, false, item === currentPage);
                }
            }
            addItem(getLoc('next', 'Next'), currentPage + 1, currentPage >= totalPages, false);
        };

        const apply = () => {
            const query = (searchInput?.value || '').trim().toLowerCase();
            const sorted = [...rows].sort(compareRows);
            const matching = [];

            for (const row of sorted) {
                const status = row.getAttribute('data-status') || '';
                const haystack = (row.getAttribute('data-search') || '').toLowerCase();
                const statusMatch = activeFilter === 'all'
                    || (activeFilter === 'active' && (status === 'active' || status === 'expiring'))
                    || status === activeFilter;
                const queryMatch = !query || haystack.includes(query);
                if (statusMatch && queryMatch) {
                    matching.push(row);
                } else {
                    row.hidden = true;
                }
                tbody.appendChild(row);
            }

            const total = matching.length;
            const totalPages = Math.max(1, Math.ceil(total / pageSize));
            if (currentPage > totalPages) currentPage = totalPages;
            const start = total > pageSize ? (currentPage - 1) * pageSize : 0;
            const end = total > pageSize ? Math.min(start + pageSize, total) : total;

            matching.forEach((row, index) => {
                row.hidden = index < start || index >= end;
            });

            if (emptyRow) {
                tbody.appendChild(emptyRow);
                emptyRow.hidden = total > 0;
            }
            if (countBadge) {
                countBadge.textContent = String(total);
            }
            updateHeaderIndicators();
            renderPagination(total, start, end);
        };

        sortHeaders.forEach(th => {
            const trigger = th.querySelector('[data-sort-trigger]') || th;
            trigger.addEventListener('click', () => {
                const key = th.getAttribute('data-sort-key');
                if (!key) return;
                if (sortKey === key) {
                    sortDir = sortDir === 'asc' ? 'desc' : 'asc';
                } else {
                    sortKey = key;
                    const type = th.getAttribute('data-sort-type') || 'number';
                    sortDir = th.getAttribute('data-sort-default') || (type === 'text' ? 'asc' : 'desc');
                }
                currentPage = 1;
                syncSortSelect();
                apply();
            });
        });

        filterButtons.forEach(button => {
            button.addEventListener('click', () => {
                activeFilter = button.getAttribute('data-key-filter') || 'all';
                currentPage = 1;
                filterButtons.forEach(btn => {
                    const selected = btn === button;
                    btn.classList.toggle('active', selected);
                    btn.setAttribute('aria-pressed', selected ? 'true' : 'false');
                });
                apply();
            });
        });

        searchInput?.addEventListener('input', () => {
            currentPage = 1;
            apply();
        });

        sortSelect?.addEventListener('change', () => {
            const val = sortSelect.value || 'created-desc';
            if (val === 'custom') return;
            const parts = val.split('-');
            if (parts.length === 2) {
                sortKey = parts[0];
                sortDir = parts[1] === 'asc' ? 'asc' : 'desc';
            }
            currentPage = 1;
            apply();
        });

        clearBtn?.addEventListener('click', () => {
            if (searchInput) searchInput.value = '';
            activeFilter = 'all';
            currentPage = 1;
            filterButtons.forEach(btn => {
                const selected = btn.getAttribute('data-key-filter') === 'all';
                btn.classList.toggle('active', selected);
                btn.setAttribute('aria-pressed', selected ? 'true' : 'false');
            });
            apply();
            searchInput?.focus();
        });

        // Initial render so >50 keys paginate immediately on page load.
        apply();
    }

    // One-time new API key copy button (used on pages displaying #new-api-key inline).
    const copyBtn = document.getElementById('copy-new-api-key');
    const keyCode = document.getElementById('new-api-key');
    const copyStatus = document.getElementById('new-api-key-copy-status');
    if (copyBtn && keyCode) {
        copyBtn.addEventListener('click', async () => {
            copyBtn.disabled = true;
            try {
                await navigator.clipboard.writeText(keyCode.textContent || '');
                if (copyStatus) copyStatus.textContent = getLoc('copied', 'Copied');
            } catch {
                if (copyStatus) copyStatus.textContent = getLoc('copy-failed', getLoc('failed', 'Copy failed. Copy the selected text manually.'));
                keyCode.focus();
                const range = document.createRange();
                range.selectNodeContents(keyCode);
                const selection = window.getSelection();
                selection?.removeAllRanges();
                selection?.addRange(range);
            } finally {
                copyBtn.disabled = false;
            }
        });
    }

    // Edit page: quick-set expiration presets (capped at 100 years).
    const expireInput = document.querySelector('input[data-utc-input][data-quick-expire-target]');
    const presetButtons = Array.from(document.querySelectorAll('[data-set-expire-days]'));
    if (expireInput && presetButtons.length > 0) {
        presetButtons.forEach(button => {
            button.addEventListener('click', () => {
                const days = Number(button.getAttribute('data-set-expire-days'));
                if (!Number.isFinite(days) || days < 1) return;
                const target = new Date(Date.now() + days * 24 * 60 * 60 * 1000);
                expireInput.value = formatLocal(target);
                expireInput.dispatchEvent(new Event('input', { bubbles: true }));
                expireInput.dispatchEvent(new Event('change', { bubbles: true }));
                presetButtons.forEach(btn => btn.classList.toggle('active', btn === button));
            });
        });

        expireInput.addEventListener('input', event => {
            if (event.isTrusted) {
                presetButtons.forEach(btn => btn.classList.remove('active'));
            }
        });
    }
})();
