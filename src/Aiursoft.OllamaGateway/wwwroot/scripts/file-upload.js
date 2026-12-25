import Uploader from './uploader.js';

function initFileUploads() {
    document.querySelectorAll('.file-upload-config:not([data-initialized])').forEach(config => {
        config.dataset.initialized = 'true';
        const getText = (key, defaultText = '') => {
            const el = config.querySelector(`span[data-key="${key}"]`);
            return el ? el.textContent : defaultText;
        };
        const addressElement = document.getElementsByName(config.dataset.fieldName)[0];

        new Uploader({
            fileInput: $('#' + config.dataset.fileInputId),
            progress: $('#' + config.dataset.progressId),
            progressbar: $('#' + config.dataset.progressbarId),
            addressInput: $(addressElement),
            sizeInMb: Number(config.dataset.sizeInMb),
            validExtensions: (config.dataset.validExtensions || '').split(' ').filter(Boolean),
            uploadUrl: config.dataset.uploadUrl,
            uploadInProgressMessage: getText('upload-in-progress')
        }).init({
            messages: {
                'default': getText('default'),
                'replace': getText('replace'),
                'remove': getText('remove'),
                'error': getText('error')
            },
            error: {
                'fileSize': getText('file-size'),
                'minWidth': getText('min-width'),
                'maxWidth': getText('max-width'),
                'minHeight': getText('min-height'),
                'maxHeight': getText('max-height'),
                'imageFormat': getText('image-format'),
                'fileExtension': getText('file-extension')
            }
        });
    });
}

if (document.readyState === 'complete') {
    initFileUploads();
} else {
    window.addEventListener('load', initFileUploads);
}
