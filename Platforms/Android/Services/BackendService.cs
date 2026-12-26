using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;
using AndroidX.Core.App;
using Manta.Helpers;
using Manta.Models;
using System.Text;

namespace Manta.Services;

[Register(AppConstants.ApplicationId + ".BackendService")]
public class BackendService : Service
{
    private readonly string _notificationChannelId = "BackendServiceChannel";
    private NotificationCompat.Builder? _notificationBuilder;
    private NotificationManager? _notificationManager;

    private CancellationTokenSource? _torCts;
    private CancellationTokenSource? _daemonCts;
    private TaskCompletionSource? _torReadyTCS;

    public BackendService()
    {
        
    }

#pragma warning disable CA1416
    private void CreateNotificationChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            return;

        var channel = new NotificationChannel(_notificationChannelId, "Haveno", NotificationImportance.Low)
        {
            Description = "Channel for Haveno backend",
            LockscreenVisibility = NotificationVisibility.Secret
        };

        channel.EnableLights(false);
        channel.EnableVibration(false);
        channel.SetShowBadge(false);

        var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
        notificationManager?.CreateNotificationChannel(channel);
    }
#pragma warning restore

    private void ShowNotification()
    {
        if (string.IsNullOrEmpty(PackageName) || PackageManager is null)
            return;

        var intent = PackageManager.GetLaunchIntentForPackage(PackageName);
        var pendingIntent = PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable);

        if (_notificationBuilder is null)
        {
            _notificationManager = (NotificationManager?)GetSystemService(Context.NotificationService);
            _notificationBuilder = new NotificationCompat.Builder(this, _notificationChannelId)
                .SetSmallIcon(Resource.Drawable.small_icon)?
                .SetContentIntent(pendingIntent)?
                .SetPriority(NotificationCompat.PriorityMin)?
                .SetVisibility(NotificationCompat.VisibilitySecret)?
                .SetCategory(Notification.CategoryService)?
                .SetShowWhen(false)?
                .SetSilent(true)?
                .SetOngoing(true);
        }

        _notificationBuilder.MActions?.Clear();

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            StartForeground(1, _notificationBuilder.Build(), Android.Content.PM.ForegroundService.TypeSpecialUse);
        }
        else
        {
            StartForeground(1, _notificationBuilder.Build());
        }
    }

    public override void OnCreate()
    {
        base.OnCreate();

        if (_notificationManager is null)
        {
            _notificationManager = (NotificationManager?)GetSystemService(Context.NotificationService);
        }

        CreateNotificationChannel();
    }

    [return: GeneratedEnum]
    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        if (intent is null)
            return StartCommandResult.RedeliverIntent;

        switch (intent.Action)
        {
            case "ACTION_STOP_BACKEND":
                ShowNotification();
                StopBackend();
                return StartCommandResult.NotSticky;
            case "ACTION_START_BACKEND":
                {
                    // TODO If running cancel
                    var password = intent.GetStringExtra("password");

                    if (password is null)
                        return StartCommandResult.RedeliverIntent;

                    ShowNotification();

                    Task.Run(() => StartBackend(password));
                }
                break;
            default: break;
        }

        return StartCommandResult.RedeliverIntent;
    }

    private void UpdateProgress(string progress, bool isDone = false)
    {
        var intent = new Intent($"{AppConstants.ApplicationId}.BACKEND_PROGRESS");
        intent.PutExtra("progress", progress);
        if (isDone)
            intent.PutExtra("isDone", isDone);

        intent.SetPackage(Android.App.Application.Context.PackageName);
        SendBroadcast(intent);
    }

    private void UpdateException(Exception exception)
    {
        var intent = new Intent($"{AppConstants.ApplicationId}.BACKEND_PROGRESS");
        intent.PutExtra("exception", exception.Message);

        intent.SetPackage(Android.App.Application.Context.PackageName);
        SendBroadcast(intent);
    }

    private void StartBackend(string password)
    {
        var serviceProvider = IPlatformApplication.Current?.Services;
        if (serviceProvider is null)
            throw new Exception("serviceProvider was null in StartBackend()");

        var havenoDaemonService = serviceProvider.GetRequiredService<IHavenoDaemonService>();
        var daemonPath = havenoDaemonService.GetDaemonPath();

        try
        {
            using var process = new Java.Lang.ProcessBuilder()
                .Command("pkill", "-x", "tor")!
                .Start();

            process!.WaitFor();
        }
        catch
        {

        }

        var useHavenoTor = AppPreferences.Get<bool>(AppPreferences.UseHavenoTor);
        if (!useHavenoTor)
        {
            _torReadyTCS = new();

            Task.Factory.StartNew(() =>
            {
                _torCts = new();

                try
                {
                    using var streamReader = Proot.RunProotUbuntuCommand("tor", _torCts.Token);

                    string? lastWarn = null;

                    string? line;
                    while (!_torCts.IsCancellationRequested && (line = streamReader.ReadLine()) is not null)
                    {
#if DEBUG
                        Console.WriteLine(line);
#endif
                        if (line.Contains("[warn]"))
                            lastWarn = line;

                        if (line.Contains("[err]"))
                            throw new Exception($"Tor failed to start with error: {line}. Warning: {lastWarn}");

                        int lastPercentage = 0;
                            
                        for (int i = 0; i < line.Length; i++)
                        {
                            if (line[i] == '%')
                            {
                                StringBuilder stringBuilder = new();
                                for (int j = i - 1; j > 0; j--)
                                {
                                    if (line[j] > '9' || line[j] < '0')
                                        break;

                                    stringBuilder.Append(line[j]);
                                }

                                if (stringBuilder.Length > 0)
                                {
                                    var percentage = int.Parse(stringBuilder.ToString().Reverse().ToArray());

                                    if (percentage > lastPercentage)
                                    {
                                        lastPercentage = percentage;

                                        UpdateProgress($"Tor bootstrapping: {percentage}%");

                                        if (percentage == 100)
                                        {
                                            _torReadyTCS.SetResult();
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Android.Util.Log.Error("haveno", e.ToString());
                    UpdateException(e);
                    StopBackend();
                    throw;
                }
            }, TaskCreationOptions.LongRunning);
        }

        Task.Factory.StartNew(async () =>
        {
            if (_torReadyTCS is not null)
                await _torReadyTCS.Task;

            UpdateProgress("Starting daemon");

            _daemonCts = new();

            try
            {
#if DEBUG
                var logLevel = "--logLevel=INFO";
#else
            // Have to leave this as INFO for now as we parse the output
            var logLevel = "--logLevel=INFO";
            //var logLevel = "--logLevel=OFF";
#endif
                using var streamReader = Proot.RunProotUbuntuCommand(
                    "java", 
                    _daemonCts.Token, 
                    "-Xmx2G", 
                    "-jar", 
                    $"{Path.Combine(daemonPath, "daemon.jar")}",
                    logLevel, 
                    "--maxMemory=1200", 
                    "--disableRateLimits=true", 
                    $"--baseCurrencyNetwork={AppConstants.Network}",
                    "--ignoreLocalXmrNode=true", 
                    "--useDevPrivilegeKeys=false", 
                    "--nodePort=9999", 
                    $"--appName={AppConstants.HavenoAppName}",
                    $"--apiPassword={password}", 
                    "--apiPort=3201", 
                    "--passwordRequired=true", 
                    useHavenoTor ? "" : "--torControlHost=127.0.0.1",
                    useHavenoTor ? "" : "--torControlPort=9061",
                    $"--useNativeXmrWallet={AppPreferences.Get<bool>(AppPreferences.UseNativeXmrWallet).ToString().ToLowerInvariant()}");

                string? line;
                while (!_daemonCts.IsCancellationRequested && (line = streamReader.ReadLine()) is not null)
                {
#if DEBUG
                    Console.WriteLine(line);
#endif
                    if (line.Contains("fatal error:") || line.Contains("proot error:"))
                    {
                        throw new Exception(line);
                    }
                    else if (line.Contains("Init wallet") || line.Contains("Interactive login required"))
                    {
                        UpdateProgress("Initializing wallet", true);
                    }
                }
            }
            catch (Exception e)
            {
                Android.Util.Log.Error("haveno", e.ToString());
                UpdateException(e);
                StopBackend();
                throw;
            }
        }, TaskCreationOptions.LongRunning);
    }

    private void StopBackend()
    {
        _daemonCts?.Cancel();
        _daemonCts?.Dispose();

        _torCts?.Cancel();
        _torCts?.Dispose();

        SendBroadcast(new Intent($"{AppConstants.ApplicationId}.BACKEND_EXIT").SetPackage(Android.App.Application.Context.PackageName));
        StopSelf();
    }

    public override IBinder? OnBind(Intent? intent)
    {
        return null;
    }
}
