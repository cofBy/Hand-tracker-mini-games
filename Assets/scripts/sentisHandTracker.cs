using System;
using System.Collections.Generic;
using TMPro;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.UI;

public class sentisHandTracker : MonoBehaviour
{
    [Header("Detecting Palms")]
    public ModelAsset palmModelAsset;
    public float palmZoom;
    Model runtimePalmModel;
    Worker palmWorker;
    Tensor<float> palmInputTensor;

    [Range(0f, 1f)] public float scoreThreshold = 0.5f;
    [Range(0f, 1f)] public float iouThreshold = 0.3f;
    [Range(1f, 3f)] public float flexedThreshold = 0.3f;

    [Header("Multi-hand")]
    [Range(1, 4)] public int maxHands = 2;

    List<Vector2> anchors = new List<Vector2>();
    TextureTransform nhwcTransform;
                                                                
    [Header("Tracking Hands")]
    public ModelAsset model;
    Model runtimeModel;
    Worker worker;
    Tensor<float> inputTensor;

    [Header("Camera Feed")]
    WebCamTexture webCam;
    RenderTexture croppedHandBuffer;
    Material blitMaterial;

    [Header("Visualize Hand")]
    public Transform joint;
    public Canvas canvas;
    public LineRenderer fingerPrefap;

    List<List<Transform>> jointInstancesPerHand = new List<List<Transform>>();
    List<List<LineRenderer>> fingersPerHand = new List<List<LineRenderer>>();

    [Header("info")]
    [NonSerialized] public Vector2[,] oldHandLandmarks = new Vector2[21,1];
    [NonSerialized] public Vector2[,] handLandmarks    = new Vector2[21,1];
    [NonSerialized] public Vector2[,] newHandLandmarks = new Vector2[21,1];

    [Header("rotating camera")]
    RenderTexture rotatedCam;
    float cameraAngle;
    WebCamDevice flipCamera;

    [Header("Debugging")]
    public RawImage croppedPalm;
    public RawImage cameraFeed;
    public TextMeshProUGUI isFlexedText;
    public TextMeshProUGUI isRightHandText;

    [Header("performance")]
    public float handRefreshRate;
    float interpProgress;
    public float palmRefreshRateMultiplier;
    float palmTimer;

    public TextMeshProUGUI frameRateDisplay;
    public Slider refreshRateSlider;
    bool didUpdateCamera;

    float clampedScore;
    float logitThreshold;

    public bool lookForHand;
    List<Candidate> handCandidates;

    Camera cameraMain;

    int[][] fingerJoints = new int[][]
    {
        new int[] {0,1,2,3,4},    // thumb
        new int[] {0,5,6,7,8},    // index
        new int[] {0,9,10,11,12}, // middle
        new int[] {0,13,14,15,16},// ring
        new int[] {0,17,18,19,20} // pinky
    };
    struct Candidate
    {
        public Rect box;
        public float score;
        public float angle;
    }

    private void Start()
    {
        cameraMain = Camera.main;

        oldHandLandmarks = new Vector2[21,maxHands];
        handLandmarks = new Vector2[21,maxHands];
        newHandLandmarks = new Vector2[21,maxHands];

        float clampedScore = Mathf.Clamp(scoreThreshold, 1e-6f, 1f - 1e-6f);
        float logitThreshold = Mathf.Log(clampedScore / (1f - clampedScore));
        lookForHand = true;

        Application.RequestUserAuthorization(UserAuthorization.WebCam);
        Shader blitShader = Shader.Find("Hidden/BlitCopy") ?? Shader.Find("Unlit/Texture");
        blitMaterial = new Material(blitShader);

        WebCamDevice? frontCam = null;
        foreach (WebCamDevice d in WebCamTexture.devices)
        {
            if (d.isFrontFacing)
            {
                frontCam = d;
                break;
            }
        }
        WebCamDevice device = frontCam ?? WebCamTexture.devices[0];
        webCam = new WebCamTexture(device.name, 320, 240, refreshRateSlider != null ? 15 : (int)handRefreshRate);
        webCam.Play();
        flipCamera = device;

        for (int h = 0; h < maxHands; h++)
        {
            var joints = new List<Transform>();
            for (int i = 0; i < 21; i++)
            {
                Transform jointInstance = Instantiate(joint, transform);
                jointInstance.gameObject.SetActive(false);
                joints.Add(jointInstance);
            }
            jointInstancesPerHand.Add(joints);

            var fingerSet = new List<LineRenderer>();
            for (int f = 0; f < 5; f++)
            {
                LineRenderer lineInstance = Instantiate(fingerPrefap, transform);
                lineInstance.positionCount = fingerJoints[f].Length;
                lineInstance.gameObject.SetActive(false);
                fingerSet.Add(lineInstance);
            }
            fingersPerHand.Add(fingerSet);
        }

        runtimePalmModel = ModelLoader.Load(palmModelAsset);
        palmWorker = new Worker(runtimePalmModel, BackendType.CPU);
        palmInputTensor = new Tensor<float>(new TensorShape(1, 192, 192, 3));
        nhwcTransform = new TextureTransform().SetTensorLayout(TensorLayout.NHWC);

        anchors = GeneratePalmAnchors();

        runtimeModel = ModelLoader.Load(model);
        worker = new Worker(runtimeModel, BackendType.CPU);
        inputTensor = new Tensor<float>(new TensorShape(1, 224, 224, 3));

        croppedHandBuffer = new RenderTexture(224, 224, 0, RenderTextureFormat.ARGB32);
        croppedHandBuffer.Create();
        if (croppedPalm != null) croppedPalm.texture = croppedHandBuffer;

        rotatedCam = new RenderTexture(320, 240, 0, RenderTextureFormat.ARGB32);
        rotatedCam.Create();

        if (rotatedCam != null && cameraFeed != null)
        {
            cameraFeed.texture = rotatedCam;
            if (flipCamera.isFrontFacing) cameraFeed.uvRect = new Rect(1, 0, -1, 1);
        }

        interpProgress = 1.0f;
    }
    List<Vector2> GeneratePalmAnchors()
    {
        var anchorsList = new List<Vector2>();
        int[] strides = { 8, 16, 16, 16 };
        const int inputSize = 192;
        const int anchorsPerCell = 2;

        foreach (int stride in strides)
        {
            int featureMapSize = inputSize / stride;
            for (int y = 0; y < featureMapSize; y++)
            {
                for (int x = 0; x < featureMapSize; x++)
                {
                    float xCenter = (x + 0.5f) / featureMapSize;
                    float yCenter = (y + 0.5f) / featureMapSize;
                    for (int a = 0; a < anchorsPerCell; a++)
                    {
                        anchorsList.Add(new Vector2(xCenter, yCenter));
                    }
                }
            }
        }
        return anchorsList;
    }
    private void Update()
    {
        if (refreshRateSlider != null) handRefreshRate = refreshRateSlider.value;
        interpProgress += Time.deltaTime * handRefreshRate;

        if (webCam.didUpdateThisFrame) didUpdateCamera = true;

        for (int h = 0; h < maxHands; h++)
        {
            if (newHandLandmarks != null)
            {
                setHandActive(h, true);

                List<Transform> joints = jointInstancesPerHand[h];
                List<LineRenderer> fingers = fingersPerHand[h];

                for (int i = 0; i < 21 && i < joints.Count; i++)
                {
                    handLandmarks[i,h] = Vector3.LerpUnclamped(oldHandLandmarks[i,h], newHandLandmarks[i,h], interpProgress);
                    joints[i].position = handLandmarks[i,h];
                }

                for (int f = 0; f < fingers.Count; f++)
                {
                    for (int p = 0; p < fingerJoints[f].Length; p++)
                    {
                        int landmarkIndex = fingerJoints[f][p];
                        fingers[f].SetPosition(p, handLandmarks[landmarkIndex,h]);
                    }
                }
                if (isFlexedText != null) isFlexedText.text = isFlexed() ? "flexed" : "extended";
            }
            else
            {
                setHandActive(h, false);
            }
        }
        if (interpProgress >= 1)
        {
            Array.Copy(newHandLandmarks, oldHandLandmarks, newHandLandmarks.Length);
            doSentis();
            palmTimer += interpProgress;
            interpProgress -= 1.0f;

            if (palmTimer >= palmRefreshRateMultiplier)
            {
                lookForHand = true;
                palmTimer -= palmRefreshRateMultiplier;
            }
        }

        frameRateDisplay.text = "fps: " + (1f / Time.smoothDeltaTime).ToString();
    }
    async void doSentis()
    {
        if (webCam == null || didUpdateCamera == false) return;
        didUpdateCamera = false;

        cameraAngle = webCam.videoRotationAngle * Mathf.Deg2Rad;
        blitRotation(webCam, rotatedCam, cameraAngle);

        if (lookForHand == true) handCandidates = PerformPalmDetection(rotatedCam);

        float scores = 0f;
        for (int h = 0; h < maxHands; h++)
        {
            if (h >= handCandidates.Count)
            {
                setHandActive(h, false);
                continue;
            }

            Candidate candidate = handCandidates[h];
            scores += candidate.score;

            Rect handRect = ExpandToSquare(candidate.box, 4f);
            if (handRect.width <= 0 || handRect.height <= 0)
            {
                setHandActive(h, false);
                continue;
            }

            CropHandRegion(rotatedCam, handRect, candidate.angle);
            TextureConverter.ToTensor(croppedHandBuffer, inputTensor, nhwcTransform);
            worker.Schedule(inputTensor);

            if (worker.PeekOutput(0) is Tensor<float> outputTensor)
            {
                using Tensor<float> cpuTensor = await outputTensor.ReadbackAndCloneAsync();
                ProcessLandmarks(cpuTensor, handRect, candidate.angle, h);
            }

            if (isRightHandText != null && worker.PeekOutput(3) is Tensor<float> handednessTensor)
            {
                using Tensor<float> cpuTensor = await handednessTensor.ReadbackAndCloneAsync();

                float handedness = cpuTensor[0];
                isRightHandText.text = handedness > 0f ? "right hand" : "left hand";
            }
        }
        lookForHand = scores < scoreThreshold * handCandidates.Count;
        Debug.Log(scores);
    }

    void setHandActive(int handIndex, bool active)
    {
        foreach (var j in jointInstancesPerHand[handIndex]) j.gameObject.SetActive(active);
        foreach (var f in fingersPerHand[handIndex]) f.gameObject.SetActive(active);
    }
    Rect ExpandToSquare(Rect box, float scale)
    {
        float w = Mathf.Clamp(box.width, 0, 1 / scale);
        float h = Mathf.Clamp(box.height, 0, 1 / scale);

        float cx = box.x + w * 0.5f;
        float cy = box.y + h * 0.5f;
        float size = Mathf.Max(w, h) * scale;

        // float extraZoom = palmZoom - 1.0f;
        //float x = Mathf.Clamp(cx - size * 0.5f, 0.0f - size - extraZoom, 1.0f + size + extraZoom);
        //float y = Mathf.Clamp(cy - size * 0.5f, 0.0f - size - extraZoom, 1.0f + size + extraZoom);
        return new Rect(cx - size * 0.5f, cy - size * 0.5f, size, size);
    }
    List<Candidate> PerformPalmDetection(RenderTexture texture)
    {
        TextureConverter.ToTensor(texture, palmInputTensor, nhwcTransform);
        palmWorker.Schedule(palmInputTensor);

        Tensor<float> rawBoxes = palmWorker.PeekOutput(0) as Tensor<float>;
        Tensor<float> rawScores = palmWorker.PeekOutput(1) as Tensor<float>;

        if (rawBoxes == null || rawScores == null) return new List<Candidate>();

        Tensor<float> boxes = rawBoxes;
        Tensor<float> scores = rawScores;

        if (boxes.count == 2016 && scores.count == 36288)
        {
            rawBoxes = scores;
            rawScores = boxes;
        }

        return ParsePalmBBoxes(rawBoxes.DownloadToArray(), rawScores.DownloadToArray());
    }
    List<Candidate> NonMaxSuppression(List<Candidate> candidates, float iouThresh, int maxResults)
    {
        candidates.Sort((a,b) => b.score.CompareTo(a.score));
        var kept = new List<Candidate>();

        while (candidates.Count > 0 && kept.Count < maxResults)
        {
            Candidate best = candidates[0];
            kept.Add(best);
            candidates.RemoveAt(0);
            candidates.RemoveAll(c => IoU(c.box, best.box) > iouThresh);
        }

        return kept;
    }
    List<Candidate> ParsePalmBBoxes(float[] boxData, float[] scoreData)
    {
        List<Candidate> candidates = new List<Candidate>();

        for (int i = 0; i < scoreData.Length; i++)
        {
            float rawScore = scoreData[i];
            if (rawScore < logitThreshold) continue;
            float confidence = 1f / (1f + Mathf.Exp(-scoreData[i]));

            float cx = boxData[i * 18 + 0 * 2 + 0] * 0.00520833333f + anchors[i].x;
            float cy = boxData[i * 18 + 0 * 2 + 1] * 0.00520833333f + anchors[i].y;
            float w  = boxData[i * 18 + 1 * 2 + 0] * 0.00520833333f;
            float h  = boxData[i * 18 + 2 * 2 + 1] * 0.00520833333f;

            float x = Mathf.Clamp01(cx - w * 0.5f);
            float y = Mathf.Clamp01(cy - h * 0.5f);

            Vector2 finger   = new Vector2(boxData[i * 18 + 4 * 2 + 0] * 0.00520833333f + anchors[i].x, boxData[i * 18 + 4 * 2 + 1] * 0.00520833333f + anchors[i].y);
            Vector2 palmBase = new Vector2(boxData[i * 18 + 2 * 2 + 0] * 0.00520833333f + anchors[i].x, boxData[i * 18 + 2 * 2 + 1] * 0.00520833333f + anchors[i].y);

            Vector2 dir = finger - palmBase;
            float handAngle = NormalizeRadians((0.5f * Mathf.PI) - Mathf.Atan2(-dir.y, dir.x));

            candidates.Add(new Candidate { box = new Rect(x, y, w, h), score = confidence, angle = handAngle });
        }

        return NonMaxSuppression(candidates, iouThreshold, maxHands);
    }

    float NormalizeRadians(float angle)
    {
        return angle - (2f * Mathf.PI) * Mathf.Floor((angle + Mathf.PI) / (2f * Mathf.PI));
    }
    float IoU(Rect a, Rect b)
    {
        float x1 = Mathf.Max(a.xMin, b.xMin);
        float y1 = Mathf.Max(a.yMin, b.yMin);
        float x2 = Mathf.Min(a.xMax, b.xMax);
        float y2 = Mathf.Min(a.yMax, b.yMax);

        float interW = Mathf.Max(0, x2 - x1);
        float interH = Mathf.Max(0, y2 - y1);
        float interArea = interW * interH;

        float unionArea = a.width * a.height + b.width * b.height - interArea;
        if (unionArea <= 0) return 0;
        return interArea / unionArea;
    }

    void CropHandRegion(Texture sourceTex, Rect area, float angleRadians)
    {
        RenderTexture.active = croppedHandBuffer;
        GL.Clear(true, true, Color.clear);

        GL.PushMatrix();
        GL.LoadOrtho();

        blitMaterial.mainTexture = sourceTex;
        blitMaterial.SetPass(0);

        Vector2 center = new Vector2(area.x + area.width * 0.5f, 1.0f - (area.y + area.height * 0.5f));
        Vector2 halfExtents = new Vector2(area.width * 0.5f, area.height * 0.5f);

        Vector2[] localCorners = new Vector2[4]
        {
            new Vector2(-halfExtents.x, -halfExtents.y),
            new Vector2(halfExtents.x, -halfExtents.y),
            new Vector2(halfExtents.x, halfExtents.y),
            new Vector2(-halfExtents.x, halfExtents.y)
        };

        float sin = Mathf.Sin(-angleRadians);
        float cos = Mathf.Cos(-angleRadians);

        GL.Begin(GL.QUADS);

        
        for (int i = 0; i < 4; i++)
        {
            float rotX = localCorners[i].x * cos - localCorners[i].y * sin;
            float rotY = localCorners[i].x * sin + localCorners[i].y * cos;
            Vector2 uv = center + new Vector2(rotX, rotY);

            GL.TexCoord2(uv.x, uv.y);

            if (i == 0) GL.Vertex3(0, 0, 0);
            if (i == 1) GL.Vertex3(1, 0, 0);
            if (i == 2) GL.Vertex3(1, 1, 0);
            if (i == 3) GL.Vertex3(0, 1, 0);
        }
        GL.End();

        GL.PopMatrix();
        RenderTexture.active = null;
    }
    void blitRotation(Texture sourceTex, RenderTexture dest, float angleRadians)
    {
        RenderTexture.active = dest;
        GL.Clear(true, true, Color.clear);
        GL.PushMatrix();
        GL.LoadOrtho();

        blitMaterial.mainTexture = sourceTex;
        blitMaterial.SetPass(0);

        Vector2[] localCorners =
        {
            new Vector2(-0.5f, -0.5f),
            new Vector2( 0.5f, -0.5f),
            new Vector2( 0.5f,  0.5f),
            new Vector2(-0.5f,  0.5f)
        };

        float sin = Mathf.Sin(angleRadians);
        float cos = Mathf.Cos(angleRadians);

        GL.Begin(GL.QUADS);
        for (int i = 0; i < 4; i++)
        {
            float rotX = localCorners[i].x * cos - localCorners[i].y * sin;
            float rotY = localCorners[i].x * sin + localCorners[i].y * cos;
            Vector2 uv = new Vector2(0.5f, 0.5f) + new Vector2(rotX, rotY);

            GL.TexCoord2(uv.x, uv.y);
            if (i == 0) GL.Vertex3(0, 0, 0);
            if (i == 1) GL.Vertex3(1, 0, 0);
            if (i == 2) GL.Vertex3(1, 1, 0);
            if (i == 3) GL.Vertex3(0, 1, 0);
        }
        GL.End();

        GL.PopMatrix();
        RenderTexture.active = null;
    }
    void ProcessLandmarks(Tensor<float> tensorData, Rect appliedCrop, float angleRadians, int h)
    {
        if (tensorData.count >= 63)
        {
            float[] data = tensorData.DownloadToArray();

            float cos = Mathf.Cos(-angleRadians);
            float sin = Mathf.Sin(-angleRadians);

            Vector2 center = new Vector2(appliedCrop.x + appliedCrop.width * 0.5f, 1f - (appliedCrop.y + appliedCrop.height * 0.5f));

            float camSize = cameraMain.orthographicSize * 2.0f;
            
            for (int i = 0; i < 63; i += 3)
            {
                float cropX = data[i + 0] * 0.00409836065f;
                float cropY = data[i + 1] * 0.00409836065f;
                float cropZ = data[i + 2] * 0.00409836065f;

                float cx = cropX - 0.5f;
                float cy = 0.5f - cropY;

                float rotX = cx * cos - cy * sin;
                float rotY = cx * sin + cy * cos;

                float globalX = center.x + rotX * appliedCrop.width;
                float globalY = center.y + rotY * appliedCrop.height;

                if (flipCamera.isFrontFacing) globalX = 1.0f - globalX;

                newHandLandmarks[i / 3,h] = new Vector2(globalX - 0.5f, globalY - 0.5f) * new Vector2((float)Screen.width / Screen.height * camSize, camSize) * palmZoom;
            }
        }
        else
        {
            newHandLandmarks = null;
        }
    }

    public Vector2 palmCenter(int index = 0)
    {
        if (handLandmarks == null) return new Vector2(0, 0);
        return Vector3.Lerp(handLandmarks[0,index], handLandmarks[9,index], 0.5f);
    }
    public bool isFlexed(int index = 0)
    {
        float sum = 0;
        float safeDistance = Vector2.Distance(handLandmarks[0,index], handLandmarks[1,index]);
        Vector2 mid = palmCenter();
        for (int i = 0; i < 5; i++)
        {
            int fingerTipIndex = (i + 1) * 4;
            sum += Vector2.Distance(handLandmarks[fingerTipIndex,index], mid) / safeDistance;
        }
        return sum / 5 < flexedThreshold;
    }

    private void OnDestroy()
    {
        palmWorker?.Dispose();
        worker?.Dispose();
        palmInputTensor?.Dispose();
        inputTensor?.Dispose();

        if (webCam != null)
        {
            webCam.Stop();
            Destroy(webCam);
        }

        rotatedCam.Release();

        if (blitMaterial != null) Destroy(blitMaterial);

        if (croppedHandBuffer != null)
        {
            croppedHandBuffer.Release();
            Destroy(croppedHandBuffer);
        }
    }
}