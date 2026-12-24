using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Util;
using Android.Widget;

namespace Morion.SqlClient.AndroidSmoke;

/// <summary>
/// Android 實機／模擬器煙霧測試主畫面；透過 Intent extras 接收 SQL Server 連線參數，
/// 並同時輸出結構化結果至 <c>logcat</c>（tag: <c>MorionAndroidSmoke</c>）與內部儲存檔案。
/// </summary>
[Activity(
    Name = "com.morion.sqlclient.androidsmoke.MainActivity",
    Label = "Morion SqlClient Android Smoke",
    MainLauncher = true,
    Exported = true)]
public sealed class MainActivity : Activity
{
    private const string LogTag = "MorionAndroidSmoke";
    private static int s_started;
    private TextView? _statusView;

    /// <inheritdoc />
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _statusView = new TextView(this)
        {
            Text = "Morion.SqlClient Android Smoke Suite running...",
            TextSize = 14f,
        };
        _statusView.SetPadding(32, 64, 32, 32);
        SetContentView(_statusView);

        if (Interlocked.Exchange(ref s_started, 1) == 0)
        {
            StartSmokeRun(Intent);
        }
    }

    private void StartSmokeRun(Intent? intent)
    {
        string? express = intent?.GetStringExtra("express");
        string? localDb = intent?.GetStringExtra("localdb");
        string? user = intent?.GetStringExtra("user");
        string? password = intent?.GetStringExtra("password");
        string? skipLiveRaw = intent?.GetStringExtra("skip_live");
        bool skipLive = string.Equals(skipLiveRaw, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(skipLiveRaw, "true", StringComparison.OrdinalIgnoreCase);

        string filesDir = FilesDir?.AbsolutePath ?? string.Empty;
        string resultFile = string.IsNullOrEmpty(filesDir) ? string.Empty : Path.Combine(filesDir, "morion-smoke-result.txt");
        if (!string.IsNullOrEmpty(resultFile) && File.Exists(resultFile))
        {
            try { File.Delete(resultFile); } catch { }
        }

        _ = Task.Run(async () =>
        {
            var sb = new System.Text.StringBuilder();
            void LogLine(string message, bool isError = false)
            {
                lock (sb)
                {
                    sb.AppendLine(message);
                }

                if (isError)
                {
                    Log.Error(LogTag, message);
                }
                else
                {
                    Log.Info(LogTag, message);
                }
            }

            bool passed = false;
            try
            {
                await AndroidSmokeRunner.RunAllAsync(express, localDb, user, password, skipLive, LogLine).ConfigureAwait(false);
                passed = true;
                LogLine("MORION_ANDROID_DONE:PASS");
            }
            catch (Exception ex)
            {
                LogLine($"FAIL: {ex}", isError: true);
                LogLine("MORION_ANDROID_DONE:FAIL", isError: true);
            }

            string finalText = (passed ? "STATUS=PASS\n" : "STATUS=FAIL\n") + sb.ToString();
            if (!string.IsNullOrEmpty(resultFile))
            {
                try
                {
                    string tmpFile = resultFile + ".tmp";
                    File.WriteAllText(tmpFile, finalText);
                    File.Move(tmpFile, resultFile, overwrite: true);
                }
                catch (Exception ioEx)
                {
                    Log.Error(LogTag, $"Failed writing result file: {ioEx}");
                }
            }

            RunOnUiThread(() =>
            {
                if (_statusView is not null)
                {
                    _statusView.Text = finalText;
                }
            });
        });
    }
}
