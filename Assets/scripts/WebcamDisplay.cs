using System.Collections;
using UnityEngine;
using UnityEngine.UI;

public class WebcamDisplay : MonoBehaviour
{
    WebCamTexture webcamTexture;

    IEnumerator Start()
    {
        // Request macOS camera authorization
        yield return Application.RequestUserAuthorization(UserAuthorization.WebCam);

        if (Application.HasUserAuthorization(UserAuthorization.WebCam))
        {
            WebCamDevice[] devices = WebCamTexture.devices;
            if (devices.Length > 0)
            {
                // Uses the first available camera (usually the built-in FaceTime camera)
                webcamTexture = new WebCamTexture(devices[0].name);

                // Assign texture to UI RawImage OR 3D Renderer
                if (TryGetComponent<RawImage>(out RawImage rawImage))
                {
                    rawImage.texture = webcamTexture;
                }
                else if (TryGetComponent<Renderer>(out Renderer meshRenderer))
                {
                    meshRenderer.material.mainTexture = webcamTexture;
                }

                webcamTexture.Play();
            }
            else
            {
                Debug.LogWarning("No webcam detected.");
            }
        }
        else
        {
            Debug.LogError("Webcam permission denied.");
        }
    }

    void OnDestroy()
    {
        // Always stop the camera when closing to free up the hardware
        if (webcamTexture != null && webcamTexture.isPlaying)
        {
            webcamTexture.Stop();
        }
    }
}
