using System.Collections;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using TMPro;
using ULMLoader.API;
using UnityEngine;

namespace ULMLoader.Patches;

[HarmonyPatch(typeof(SplashManager), nameof(SplashManager.Update))]
internal static class SplashManagerPatch
{
    private static bool _started;
    private static bool _completed;

    private static bool Prefix(SplashManager __instance)
    {
        if (!OperatingSystem.IsWindows() || !LocalModel.HasRequest || _completed || !__instance.doneLoadingRefdata)
            return true;
        if (!_started)
        {
            _started = true;
            __instance.StartCoroutine(Load(__instance).WrapToIl2Cpp());
        }
        return false;
    }

    private static IEnumerator Load(SplashManager splash)
    {
        TextMeshPro? text = null;
        try
        {
            text = UnityEngine.Object.Instantiate(splash.errorPopup.InfoText);
            text.transform.SetParent(null);
            text.transform.localPosition = new Vector3(0f, -0.4f, -10f);
            text.fontSize = 0.55f;
            text.alignment = TextAlignmentOptions.Center;
            text.color = Color.white;
        }
        catch (Exception ex) { LoaderPlugin.Log.LogWarning($"Splash text unavailable: {ex.Message}"); }

        // Snapshotting immutable status objects keeps all Unity access on the game thread.
        Task task = LocalModel.LoadAsync();
        LoaderStatus? previous = null;
        while (!task.IsCompleted)
        {
            var status = LocalModel.Status;
            if (text != null) text.text = Display(status);
            if (status != previous)
            {
                LoaderPlugin.Log.LogInfo($"[Splash] {Display(status).Replace('\n', ' ')}");
                previous = status;
            }
            yield return null;
        }
        bool failed = task.IsFaulted || task.IsCanceled;
        if (task.IsFaulted) LoaderPlugin.Log.LogError(task.Exception!.GetBaseException());
        if (text != null)
        {
            text.text = failed ? "Local model unavailable.\nCheck ULMLoader logs." : LocalModel.Status.Message;
            text.color = failed ? new Color(1f, 0.4f, 0.4f, 1f) : Color.white;
        }
        yield return new WaitForSeconds(failed ? 4f : 0.8f);
        if (text != null) UnityEngine.Object.Destroy(text.gameObject);
        _completed = true;
        splash.sceneChanger.AllowFinishLoadingScene();
        splash.startedSceneLoad = true;
    }

    private static string Display(LoaderStatus status)
    {
        if (status.BytesTotal > 0)
            return $"{status.Message}\n{status.BytesDownloaded / 1048576d:F1} / {status.BytesTotal / 1048576d:F1} MB ({100d * status.BytesDownloaded / status.BytesTotal:F0}%)";
        return status.BytesDownloaded > 0
            ? $"{status.Message}\n{status.BytesDownloaded / 1048576d:F1} MB"
            : status.Message;
    }
}
