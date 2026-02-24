export default function (view) {
    var pluginUniqueId = 'a1b2c3d4-e5f6-7890-abcd-ef1234567890';

    function loadConfig() {
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginUniqueId).then(function (config) {
            view.querySelector('#EnablePreTranscoding').checked = config.EnablePreTranscoding;
            view.querySelector('#CreditsThresholdPercent').value = config.CreditsThresholdPercent;
            view.querySelector('#PreTranscodeMinutes').value = config.PreTranscodeMinutes;
            view.querySelector('#MaxConcurrentJobs').value = config.MaxConcurrentJobs;
            view.querySelector('#MaxCacheSizeGb').value = config.MaxCacheSizeGb;
            view.querySelector('#CacheDirectory').value = config.CacheDirectory || '';
            view.querySelector('#SkipWatchedEpisodes').checked = config.SkipWatchedEpisodes;
            view.querySelector('#EnableDirectPlayInjection').checked = config.EnableDirectPlayInjection;
            Dashboard.hideLoadingMsg();
        });

        ApiClient.ajax({
            url: ApiClient.getUrl('PreTranscode/Status'),
            type: 'GET',
            dataType: 'json'
        }).then(function (status) {
            var html = '<table class="tblPreTranscodeStatus">';
            html += '<tr><td>Active Jobs:</td><td>' + status.ActiveJobs + '</td></tr>';
            html += '<tr><td>Queued Jobs:</td><td>' + status.QueuedJobs + '</td></tr>';
            html += '<tr><td>Cache Used:</td><td>' + status.CacheUsedMb + ' MB</td></tr>';
            html += '<tr><td>Cache Hits:</td><td>' + status.CacheHits + '</td></tr>';
            html += '<tr><td>Cache Misses:</td><td>' + status.CacheMisses + '</td></tr>';
            html += '</table>';
            view.querySelector('#preTranscodeStatus').innerHTML = html;
        }).catch(function () {
            view.querySelector('#preTranscodeStatus').innerHTML = '<p>Status unavailable (plugin services may not be running).</p>';
        });
    }

    view.querySelector('#PreTranscodeConfigForm').addEventListener('submit', function (e) {
        e.preventDefault();
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginUniqueId).then(function (config) {
            config.EnablePreTranscoding = view.querySelector('#EnablePreTranscoding').checked;
            config.CreditsThresholdPercent = parseInt(view.querySelector('#CreditsThresholdPercent').value, 10);
            config.PreTranscodeMinutes = parseInt(view.querySelector('#PreTranscodeMinutes').value, 10);
            config.MaxConcurrentJobs = parseInt(view.querySelector('#MaxConcurrentJobs').value, 10);
            config.MaxCacheSizeGb = parseInt(view.querySelector('#MaxCacheSizeGb').value, 10);
            config.CacheDirectory = view.querySelector('#CacheDirectory').value;
            config.SkipWatchedEpisodes = view.querySelector('#SkipWatchedEpisodes').checked;
            config.EnableDirectPlayInjection = view.querySelector('#EnableDirectPlayInjection').checked;
            ApiClient.updatePluginConfiguration(pluginUniqueId, config).then(function () {
                Dashboard.hideLoadingMsg();
                Dashboard.alert('Settings saved.');
            });
        });
        return false;
    });

    loadConfig();
}
