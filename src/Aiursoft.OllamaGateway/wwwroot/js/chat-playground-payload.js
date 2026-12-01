(function (root, factory) {
    const api = factory();
    if (typeof module === 'object' && module.exports) {
        module.exports = api;
    }
    if (root) {
        root.ChatPlaygroundPayload = api;
    }
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
    'use strict';

    const DEFAULT_MEDIA_TYPE = 'image/png';

    function parseImageDataUrl(dataUrl, fallbackMediaType) {
        const fallback = (typeof fallbackMediaType === 'string' && fallbackMediaType.trim())
            ? fallbackMediaType.trim()
            : DEFAULT_MEDIA_TYPE;

        if (typeof dataUrl !== 'string') {
            return { mediaType: fallback, base64: '' };
        }

        const commaIndex = dataUrl.indexOf(',');
        if (commaIndex < 0) {
            return { mediaType: fallback, base64: dataUrl };
        }

        const header = dataUrl.slice(0, commaIndex);
        const base64 = dataUrl.slice(commaIndex + 1);
        const match = /^data:([^;,\s]+);base64$/i.exec(header);
        const mediaType = match && match[1] ? match[1] : fallback;
        return { mediaType, base64 };
    }

    function normalizeImage(image) {
        if (typeof image === 'string') {
            if (image.startsWith('data:')) {
                return parseImageDataUrl(image, DEFAULT_MEDIA_TYPE);
            }
            return { mediaType: DEFAULT_MEDIA_TYPE, base64: image };
        }

        const mediaType = (image && typeof image.mediaType === 'string' && image.mediaType.trim())
            ? image.mediaType.trim()
            : DEFAULT_MEDIA_TYPE;
        const base64 = (image && typeof image.base64 === 'string') ? image.base64 : '';
        return { mediaType, base64 };
    }

    function toImageDataUrl(image) {
        const normalized = normalizeImage(image);
        return `data:${normalized.mediaType};base64,${normalized.base64}`;
    }

    function getEndpointForMode(mode) {
        if (mode === 'ollama') return '/api/chat';
        if (mode === 'anthropic') return '/v1/messages';
        if (mode === 'openai-responses') return '/v1/responses';
        return '/v1/chat/completions';
    }

    function buildChatRequest(mode, model, history, stream) {
        const endpoint = getEndpointForMode(mode);
        const messages = Array.isArray(history) ? history : [];

        if (mode === 'ollama') {
            return {
                endpoint,
                body: {
                    model,
                    messages: messages.map(m => {
                        const out = { role: m.role, content: m.content || '' };
                        if (Array.isArray(m.images) && m.images.length > 0) {
                            out.images = m.images.map(img => normalizeImage(img).base64);
                        }
                        return out;
                    }),
                    stream: Boolean(stream)
                }
            };
        }

        if (mode === 'anthropic') {
            return {
                endpoint,
                body: {
                    model,
                    messages: messages.map(m => {
                        const text = m.content || '';
                        const imgs = Array.isArray(m.images) ? m.images : [];
                        if (imgs.length === 0) {
                            return { role: m.role, content: text };
                        }
                        const content = [];
                        if (text) {
                            content.push({ type: 'text', text });
                        }
                        imgs.forEach(img => {
                            const normalized = normalizeImage(img);
                            content.push({
                                type: 'image',
                                source: {
                                    type: 'base64',
                                    media_type: normalized.mediaType,
                                    data: normalized.base64
                                }
                            });
                        });
                        return { role: m.role, content };
                    }),
                    stream: Boolean(stream)
                }
            };
        }

        if (mode === 'openai-responses') {
            return {
                endpoint,
                body: {
                    model,
                    input: messages.map(m => {
                        const text = m.content || '';
                        const imgs = Array.isArray(m.images) ? m.images : [];
                        if (imgs.length === 0) {
                            return { type: 'message', role: m.role, content: text };
                        }
                        const content = [];
                        if (text) {
                            content.push({
                                type: m.role === 'assistant' ? 'output_text' : 'input_text',
                                text
                            });
                        }
                        imgs.forEach(img => {
                            content.push({
                                type: 'input_image',
                                image_url: toImageDataUrl(img),
                                detail: 'auto'
                            });
                        });
                        return { type: 'message', role: m.role, content };
                    }),
                    stream: Boolean(stream)
                }
            };
        }

        // OpenAI Chat Completions (/v1/chat/completions)
        return {
            endpoint,
            body: {
                model,
                messages: messages.map(m => {
                    const text = m.content || '';
                    const imgs = Array.isArray(m.images) ? m.images : [];
                    if (imgs.length === 0) {
                        return { role: m.role, content: text };
                    }
                    const content = [];
                    if (text) {
                        content.push({ type: 'text', text });
                    }
                    imgs.forEach(img => {
                        content.push({
                            type: 'image_url',
                            image_url: { url: toImageDataUrl(img) }
                        });
                    });
                    return { role: m.role, content };
                }),
                stream: Boolean(stream)
            }
        };
    }

    return {
        parseImageDataUrl,
        normalizeImage,
        toImageDataUrl,
        getEndpointForMode,
        buildChatRequest
    };
});
