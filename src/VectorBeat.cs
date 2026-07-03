using System.Collections.Generic;
using UnityEngine;

// VECTOR BEAT — a 3D directional-flick rhythm-tap arcade game.
//
// A single neon highway streams glowing ARROW notes toward a compass hit-ring in the foreground,
// locked to a 128-BPM conductor. The CORE READ is the arrow's DIRECTION (up/down/left/right) — you
// hit it by inputting that direction. This is how it differs from the other rhythm games in the
// ledger: PULSE LANES asks "which lane", DRUM RUSH asks "which type/timbre" (DON/KA); VECTOR BEAT
// asks "which way" — a directional gesture (swipe on touch, arrow keys / WASD on desktop), a single
// stream, mobile-native.
//   * PERFECT / GOOD timing windows, WRONG (opposite direction while a note is in the commit zone),
//     MISS (note passes un-hit).
//   * A streak builds COMBO -> score multiplier. Consecutive PERFECT flicks climb a PENTATONIC scale
//     (studio signature: you feel like you're playing a melody).
//   * Past a threshold, OVERDRIVE ignites (score x2, warm gold bloom, arrow trails); any WRONG/MISS
//     ends it.
//   * BIG arrows (2x) are the accents; the compass ring lights the arm you flick.
//   * Misses drain a soul charge; empty = GAME OVER -> tap / R to retry. Difficulty ramps forever.
//
// 100% code-generated for reliable WebGL with engine stripping disabled (coin-cruiser lesson):
//   * NO Rigidbody / NO colliders — notes are pure Transform-driven; hits are timing-window tests.
//   * Particles / SFX go through Juice (CreatePrimitive-based, strip-safe).
//   * Default scene camera/light/meshes are removed and rebuilt so we never double-light or shoot the
//     wrong camera (AutoShot reads Camera.main). Arrows are pooled -> no GC churn.
public class VectorBeat : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__VectorBeat");
        go.AddComponent<VectorBeat>();
        DontDestroyOnLoad(go);
    }

    // ---- conductor / chart ----
    const float BPM      = 128f;
    static float BeatDur => 60f / BPM;             // ~0.469s
    const float NOTE_Y   = 0.42f;
    const float HIT_Z    = 0f;                     // hit ring
    const float FAR_Z    = 54f;                    // notes spawn here
    const float PAST_Z   = -9f;
    const float TRAVEL   = 1.75f;                  // seconds spawn -> hit ring
    static float Speed   => (FAR_Z - HIT_Z) / TRAVEL;

    // timing windows (seconds)
    const float GREAT_W  = 0.070f;
    const float GOOD_W   = 0.135f;
    const float COMMIT_W = 0.165f;                 // flick with a note this close judges it (wrong dir = WRONG)
    const float PASS_W   = 0.155f;                 // un-hit beyond this past the ring = MISS
    const float MAX_DT   = 0.05f;

    // soul / health
    const float HP_MISS  = 0.150f;
    const float HP_WRONG = 0.085f;
    const float HP_GREAT = 0.030f;
    const float HP_GOOD  = 0.012f;
    const int   OD_COMBO = 16;                      // OVERDRIVE ignites at this combo

    enum State { Playing, Over }
    State state = State.Playing;

    enum Dir { Up = 0, Right = 1, Down = 2, Left = 3 }

    // ---- note ----
    class Note
    {
        public Transform tr;
        public Dir dir;
        public bool big;
        public float hitTime;
        public bool dead;
        public bool counted;
        public float spin;
    }
    readonly List<Note> notes = new List<Note>();
    readonly Stack<Transform> pool = new Stack<Transform>();

    // ---- scene refs ----
    Transform cam; Camera camComp;
    Transform hitRing; Material hitRingMat;
    readonly Transform[] compass = new Transform[4];
    readonly Material[] compassMat = new Material[4];
    readonly float[] compassFlash = new float[4];
    readonly List<Transform> rungs = new List<Transform>();
    Transform tintQuad;

    TextMesh hudScore, hudInfo, comboText, judgeText, banner, dbg, hint;
    Transform hpBack, hpFill;

    // ---- run state ----
    float songTime;
    int score, best, combo, maxCombo, level;
    int perfectCount, goodCount, missCount, wrongCount;
    float health = 1f;
    bool overdrive; float odFlash;
    float comboPunch, judgeTimer, judgeScale; Color judgeColor;
    float beatPulse;

    // chart generation
    float genTime; int stepIdx;
    float lastNoteTime = -10f; Dir lastDir = Dir.Up; int sameRun;

    // input / attract
    bool attract = true;
    bool pDown; Vector2 pStart; float pTime; bool flickFired;

    // hud geometry
    float halfH = 5f, halfW = 9f, hudScale = 1f; bool hudPortrait;
    const float HUD_Z = 6f, FOV = 50f;
    Vector3 camVel;
    bool showDbg; float fps; float lowHpPulse;

    // per-direction colors (cool base + vivid accents)
    static readonly Color[] DirCol =
    {
        new Color(0.30f, 0.80f, 1.00f),  // Up    cyan
        new Color(0.60f, 1.00f, 0.35f),  // Right lime
        new Color(1.00f, 0.68f, 0.20f),  // Down  amber
        new Color(1.00f, 0.35f, 0.80f),  // Left  magenta
    };
    Material[] dirMat = new Material[4];

    // pentatonic ladder (C major pentatonic across ~2.5 octaves) for the PERFECT-chain melody
    static readonly float[] Penta =
    {
        523.25f, 587.33f, 659.25f, 783.99f, 880.00f,
        1046.50f, 1174.66f, 1318.51f, 1567.98f, 1760.00f,
        2093.00f, 2349.32f
    };

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None)) Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("vbeat_best", 0);

        BuildEnvironment();
        BuildMaterials();
        BuildHighway();
        BuildCompassRing();
        BuildCamera();
        BuildHud();
        ResetRun();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.4f, bool emissive = false, float emi = 0.7f)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emissive && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    static Material AlphaMat(Color c)
    {
        var sh = Shader.Find("Sprites/Default"); if (sh == null) sh = Shader.Find("Unlit/Transparent");
        return new Material(sh) { color = c };
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    void BuildMaterials()
    {
        for (int i = 0; i < 4; i++) dirMat[i] = Mat(DirCol[i], 0.05f, 0.55f, true, 1.5f);
        hitRingMat = Mat(new Color(1f, 1f, 1f), 0.1f, 0.9f, true, 1.6f);
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.80f, 0.86f, 1f);
        sun.intensity = 0.95f;
        sun.transform.rotation = Quaternion.Euler(52f, -16f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.16f, 0.20f, 0.36f);
        RenderSettings.ambientEquatorColor = new Color(0.09f, 0.10f, 0.20f);
        RenderSettings.ambientGroundColor  = new Color(0.03f, 0.03f, 0.07f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.03f, 0.02f, 0.08f);
        RenderSettings.fogStartDistance = 30f;
        RenderSettings.fogEndDistance = 60f;
    }

    // ===================================================================== highway
    void BuildHighway()
    {
        const float trackW = 6.4f;

        var floor = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(floor); floor.name = "Floor";
        floor.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        floor.transform.localScale = new Vector3(trackW + 1.8f, FAR_Z + 20f, 1f);
        floor.transform.position = new Vector3(0f, 0f, (FAR_Z + PAST_Z) * 0.5f);
        floor.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.045f, 0.05f, 0.12f), 0f, 0.25f, true, 0.20f);

        var railMat = Mat(new Color(0.25f, 0.55f, 0.9f), 0f, 0.7f, true, 1.15f);
        for (int s = -1; s <= 1; s += 2)
        {
            var d = GameObject.CreatePrimitive(PrimitiveType.Cube);
            NoCollide(d); d.name = "Rail";
            d.transform.localScale = new Vector3(0.14f, 0.06f, FAR_Z + 18f);
            d.transform.position = new Vector3(s * trackW * 0.5f, 0.03f, (FAR_Z + PAST_Z) * 0.5f);
            d.GetComponent<Renderer>().sharedMaterial = railMat;
        }

        int rungCount = 16;
        var rungMat = Mat(new Color(0.30f, 0.44f, 0.72f), 0f, 0.6f, true, 0.75f);
        float rungSpacing = Speed * BeatDur;
        for (int i = 0; i < rungCount; i++)
        {
            var r = GameObject.CreatePrimitive(PrimitiveType.Cube);
            NoCollide(r); r.name = "Rung";
            r.transform.localScale = new Vector3(trackW + 0.7f, 0.03f, 0.10f);
            r.transform.position = new Vector3(0f, 0.02f, HIT_Z + i * rungSpacing);
            r.GetComponent<Renderer>().sharedMaterial = rungMat;
            rungs.Add(r.transform);
        }
    }

    // ===================================================================== compass hit-ring
    void BuildCompassRing()
    {
        hitRing = GameObject.CreatePrimitive(PrimitiveType.Cylinder).transform;
        NoCollide(hitRing.gameObject); hitRing.name = "HitRing";
        hitRing.localScale = new Vector3(3.0f, 0.03f, 3.0f);
        hitRing.position = new Vector3(0f, 0.05f, HIT_Z);
        hitRing.GetComponent<Renderer>().sharedMaterial = hitRingMat;

        // four compass arms — small arrows at the RING EDGE pointing outward, one per direction,
        // dim until flicked (a clean compass rose, not a blob at the center where notes land)
        Vector3[] dirVec = { Vector3.forward, Vector3.right, Vector3.back, Vector3.left };
        for (int i = 0; i < 4; i++)
        {
            var arm = new GameObject("Compass" + i).transform;
            arm.position = new Vector3(0f, 0.14f, HIT_Z) + dirVec[i] * 1.42f;
            arm.rotation = Quaternion.Euler(0f, DirYaw((Dir)i), 0f);
            compassMat[i] = Mat(DirCol[i], 0.05f, 0.5f, true, 0.4f);
            BuildArrowMesh(arm, compassMat[i], 0.5f, 1.5f);
            compass[i] = arm;
        }
    }

    // yaw (deg) so a +Z-pointing arrow points the given screen direction
    static float DirYaw(Dir d)
    {
        switch (d)
        {
            case Dir.Up:    return 0f;      // +Z (far)  = screen up
            case Dir.Right: return 90f;     // +X        = screen right
            case Dir.Down:  return 180f;    // -Z (near) = screen down
            default:        return 270f;    // -X        = screen left
        }
    }

    // Build a flat chevron arrow (points +Z) under `parent`. thin in Y so it lies on the track.
    void BuildArrowMesh(Transform parent, Material m, float scale, float headThick)
    {
        // shaft
        var shaft = GameObject.CreatePrimitive(PrimitiveType.Cube);
        NoCollide(shaft); shaft.name = "shaft";
        shaft.transform.SetParent(parent, false);
        shaft.transform.localScale = new Vector3(0.24f * scale, 0.12f * scale, 0.92f * scale);
        shaft.transform.localPosition = new Vector3(0f, 0f, -0.18f * scale);
        shaft.GetComponent<Renderer>().sharedMaterial = m;

        // two chevron head arms meeting at the +Z tip
        float tip = 0.55f * scale;
        float armLen = 0.95f * scale, halfLen = armLen * 0.5f;
        for (int s = -1; s <= 1; s += 2)
        {
            float ang = 38f * s;                                   // +38 arm sweeps to -X, -38 to +X
            var arm = GameObject.CreatePrimitive(PrimitiveType.Cube);
            NoCollide(arm); arm.name = "head";
            arm.transform.SetParent(parent, false);
            arm.transform.localScale = new Vector3(0.24f * scale * headThick * 0.6f, 0.12f * scale, armLen);
            arm.transform.localRotation = Quaternion.Euler(0f, ang, 0f);
            var axis = new Vector3(Mathf.Sin(ang * Mathf.Deg2Rad), 0f, Mathf.Cos(ang * Mathf.Deg2Rad));
            arm.transform.localPosition = new Vector3(0f, 0f, tip) - axis * halfLen;
            arm.GetComponent<Renderer>().sharedMaterial = m;
        }
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.02f, 0.02f, 0.07f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 140f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 7.8f, -12.6f);
        cam.rotation = Quaternion.Euler(26f, 0f, 0f);
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align = TextAlignment.Center)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor; t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, float emi)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = Mat(c, 0f, 0.5f, true, emi);
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.09f, Color.white, TextAnchor.UpperLeft, TextAlignment.Left);
        hudInfo  = MakeText(0.055f, new Color(0.82f, 0.92f, 1f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText = MakeText(0.14f, new Color(1f, 0.9f, 0.4f), TextAnchor.MiddleCenter);
        judgeText = MakeText(0.1f, Color.white, TextAnchor.MiddleCenter);
        banner   = MakeText(0.12f, Color.white, TextAnchor.MiddleCenter);
        hint     = MakeText(0.05f, new Color(0.85f, 0.92f, 1f), TextAnchor.MiddleCenter);
        dbg      = MakeText(0.04f, new Color(0.6f, 1f, 0.7f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        hpBack = MakeBar(new Color(0.16f, 0.06f, 0.10f), 0.2f);
        hpFill = MakeBar(new Color(0.3f, 0.9f, 1f), 0.8f);

        var t = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(t);
        t.GetComponent<Renderer>().sharedMaterial = AlphaMat(new Color(1f, 0.6f, 0.15f, 0f));
        t.transform.SetParent(cam, false);
        t.transform.localPosition = new Vector3(0f, 0f, HUD_Z + 1.5f);
        t.transform.localScale = new Vector3(90f, 60f, 1f);
        tintQuad = t.transform;

        comboText.text = ""; judgeText.text = ""; banner.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        hudScale = Mathf.Clamp(halfW / 7f, 0.4f, 1.25f);
        bool portrait = aspect < 0.95f;
        hudPortrait = portrait;
        float ix = halfW * 0.95f, topY = halfH * 0.78f;

        hudScore.transform.localPosition = new Vector3(-ix, topY, HUD_Z); hudScore.characterSize = (portrait ? 0.066f : 0.085f) * hudScale;
        hudInfo.transform.localPosition  = new Vector3( ix, topY, HUD_Z); hudInfo.characterSize  = (portrait ? 0.044f : 0.052f) * hudScale;
        dbg.transform.localPosition      = new Vector3(-ix, -halfH * 0.44f, HUD_Z); dbg.characterSize = 0.038f * hudScale;

        comboText.transform.localPosition = new Vector3(0f, halfH * 0.36f, HUD_Z);
        judgeText.transform.localPosition = new Vector3(0f, halfH * 0.15f, HUD_Z);
        banner.transform.localPosition    = new Vector3(0f, halfH * 0.06f, HUD_Z); banner.characterSize = (portrait ? 0.062f : 0.10f) * hudScale;
        hint.transform.localPosition      = new Vector3(0f, -halfH * 0.64f, HUD_Z); hint.characterSize = (portrait ? 0.04f : 0.05f) * hudScale;

        float hw = halfW * 1.9f, hh = halfH * 0.026f, hy = halfH * 0.95f;
        hpBack.localPosition = new Vector3(0f, hy, HUD_Z); hpBack.localScale = new Vector3(hw, hh, 1f);
        RefreshHpBar(hw, hh, hy);
    }

    float hpW, hpH, hpY;
    void RefreshHpBar(float w, float h, float y) { hpW = w; hpH = h; hpY = y; RefreshHpBar(); }
    void RefreshHpBar()
    {
        float f = Mathf.Clamp01(health);
        hpFill.localScale = new Vector3(hpW * f, hpH * 0.8f, 1f);
        hpFill.localPosition = new Vector3(-hpW * 0.5f + hpW * f * 0.5f, hpY, HUD_Z - 0.02f);
        var col = Color.Lerp(new Color(1f, 0.3f, 0.35f), new Color(0.35f, 0.9f, 1f), f);
        var r = hpFill.GetComponent<Renderer>();
        if (r.sharedMaterial.HasProperty("_BaseColor")) r.sharedMaterial.SetColor("_BaseColor", col);
        if (r.sharedMaterial.HasProperty("_Color")) r.sharedMaterial.SetColor("_Color", col);
        if (r.sharedMaterial.HasProperty("_EmissionColor")) r.sharedMaterial.SetColor("_EmissionColor", col * 0.8f);
    }

    void SetTint(Color c) { tintQuad.GetComponent<Renderer>().sharedMaterial.color = c; }

    // ===================================================================== run reset
    void ResetRun()
    {
        for (int i = notes.Count - 1; i >= 0; i--) ReleaseNote(notes[i]);
        notes.Clear();

        state = State.Playing;
        songTime = 0f; score = 0; combo = 0; maxCombo = 0; level = 1;
        perfectCount = goodCount = missCount = wrongCount = 0;
        health = 1f; overdrive = false; odFlash = 0f; lowHpPulse = 0f;
        comboPunch = 0f; judgeTimer = 0f;
        genTime = 2.1f; stepIdx = 0; lastNoteTime = -10f; lastDir = Dir.Up; sameRun = 0;

        attract = true;
        SetTint(new Color(1f, 0.6f, 0.15f, 0f));
        comboText.text = ""; judgeText.text = ""; banner.text = "";
        hudScore.gameObject.SetActive(true); hudInfo.gameObject.SetActive(true);
        hint.text = "FLICK / ARROWS  the way the arrow points";
        RefreshHud(); RefreshHpBar();
    }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        HandleInput();

        if (state == State.Playing) UpdatePlaying(dt);
        if (attract && state == State.Playing) AttractPlay(dt);

        UpdateRungs(dt);
        UpdateCameraAndHud(dt);
        UpdateFx(dt);
    }

    // ---------------------------------------------------------------- input
    void HandleInput()
    {
        if (state == State.Over)
        {
            if (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Space) ||
                AnyDirKeyDown() || Input.GetMouseButtonDown(0) || AnyTouchBegan())
                ResetRun();
            return;
        }

        // keyboard: arrow keys + WASD
        if (Input.GetKeyDown(KeyCode.UpArrow)    || Input.GetKeyDown(KeyCode.W)) HumanFlick(Dir.Up);
        if (Input.GetKeyDown(KeyCode.DownArrow)  || Input.GetKeyDown(KeyCode.S)) HumanFlick(Dir.Down);
        if (Input.GetKeyDown(KeyCode.LeftArrow)  || Input.GetKeyDown(KeyCode.A)) HumanFlick(Dir.Left);
        if (Input.GetKeyDown(KeyCode.RightArrow) || Input.GetKeyDown(KeyCode.D)) HumanFlick(Dir.Right);

        // pointer flick (touch + mouse) — fire the moment the drag delta exceeds a threshold
        HandleFlick();
    }

    void HandleFlick()
    {
        bool down = Input.GetMouseButton(0) || Input.touchCount > 0;
        Vector2 pos = Input.touchCount > 0 ? Input.GetTouch(0).position
                                           : (Vector2)Input.mousePosition;

        if (down && !pDown)
        {
            pDown = true; pStart = pos; pTime = Time.time; flickFired = false;
            if (EngageManual()) flickFired = true; // first contact starts a fresh run (don't also hit)
        }
        else if (down && pDown && !flickFired)
        {
            Vector2 d = pos - pStart;
            float thr = Mathf.Max(28f, Screen.width * 0.045f);
            if (d.magnitude >= thr)
            {
                flickFired = true;
                Dir dir = Mathf.Abs(d.x) > Mathf.Abs(d.y)
                        ? (d.x > 0 ? Dir.Right : Dir.Left)
                        : (d.y > 0 ? Dir.Up : Dir.Down);
                HumanFlick(dir);
            }
        }
        else if (!down && pDown)
        {
            // a quick tap with no drag = still a "commit" — resolve toward the nearest note's dir so
            // taps aren't dead on mobile (fires only if a note is genuinely in the commit zone)
            if (!flickFired && Time.time - pTime < 0.25f)
            {
                Note n = NearestCommit();
                if (n != null) HumanFlick(n.dir);
            }
            pDown = false; flickFired = false;
        }
    }

    bool AnyDirKeyDown()
    {
        return Input.GetKeyDown(KeyCode.UpArrow) || Input.GetKeyDown(KeyCode.DownArrow) ||
               Input.GetKeyDown(KeyCode.LeftArrow) || Input.GetKeyDown(KeyCode.RightArrow) ||
               Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.A) ||
               Input.GetKeyDown(KeyCode.S) || Input.GetKeyDown(KeyCode.D);
    }

    bool AnyTouchBegan()
    {
        for (int i = 0; i < Input.touchCount; i++) if (Input.GetTouch(i).phase == TouchPhase.Began) return true;
        return false;
    }

    void HumanFlick(Dir dir)
    {
        if (EngageManual()) return;                // first input starts a fresh run (gentle opening)
        if (state != State.Playing) return;
        Flick(dir);
    }

    // Transition from the attract demo to a player-controlled run: restart fresh at song 0 so every
    // player gets the gentle ramp instead of being dropped into the middle of the demo.
    bool EngageManual()
    {
        if (attract && state == State.Playing)
        {
            ResetRun();
            attract = false;
            hint.text = "FLICK / ARROWS  the way the arrow points";
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- playing
    void UpdatePlaying(float dt)
    {
        songTime += dt;
        level = 1 + Mathf.FloorToInt(songTime / 22f);
        GenerateNotes();
        UpdateNotes(dt);

        notes.RemoveAll(n => n.dead);

        overdrive = combo >= OD_COMBO;
        beatPulse = 1f - Mathf.Repeat(songTime, BeatDur) / BeatDur;

        RefreshHud();
        RefreshHpBar();

        if (health <= 0f) GameOver();
    }

    // ---------------------------------------------------------------- chart generation
    void GenerateNotes()
    {
        float horizon = songTime + TRAVEL + 0.05f;
        float step = BeatDur * 0.5f;               // eighth-note grid
        int guard = 0;
        while (genTime < horizon && guard++ < 64)
        {
            GenStep(genTime, stepIdx);
            stepIdx++;
            genTime += step;
        }
    }

    void GenStep(float t, int idx)
    {
        float d = Mathf.Clamp01(t / 95f);          // difficulty 0..1 over ~95s
        bool onBeat = (idx % 2 == 0);

        float p = onBeat ? (0.60f + 0.34f * d) : (0.05f + 0.44f * d);
        if (Random.value > p) return;
        if (t - lastNoteTime < 0.15f) return;

        Dir dir = PickDir(d);
        bool big = onBeat && d > 0.28f && Random.value < 0.05f + 0.10f * d;
        PlaceNote(dir, t, big);
    }

    Dir PickDir(float d)
    {
        // sometimes extend a run of the same direction (satisfying), otherwise change; cap run at 3
        bool keep = sameRun < 3 && Random.value < 0.22f;
        Dir dir;
        if (keep) dir = lastDir;
        else
        {
            dir = (Dir)Random.Range(0, 4);
            // early game: bias away from long same-dir chains and toward readable changes
            if (dir == lastDir) dir = (Dir)(((int)dir + 1 + Random.Range(0, 3)) % 4);
        }
        if (dir == lastDir) sameRun++; else sameRun = 0;
        return dir;
    }

    void PlaceNote(Dir dir, float hitTime, bool big)
    {
        lastNoteTime = hitTime; lastDir = dir;
        var tr = Acquire();
        float rem = hitTime - songTime;
        float z = Mathf.Lerp(HIT_Z, FAR_Z, Mathf.Clamp01(rem / TRAVEL));
        float s = big ? 1.9f : 1.25f;
        tr.localScale = new Vector3(s, s, s);
        tr.rotation = Quaternion.Euler(0f, DirYaw(dir), 0f);
        tr.position = new Vector3(0f, NOTE_Y, z);
        RecolorArrow(tr, dirMat[(int)dir]);
        notes.Add(new Note { tr = tr, dir = dir, big = big, hitTime = hitTime, dead = false, counted = false, spin = 0f });
    }

    Transform Acquire()
    {
        if (pool.Count > 0) { var t = pool.Pop(); t.gameObject.SetActive(true); return t; }
        var parent = new GameObject("Arrow").transform;
        BuildArrowMesh(parent, dirMat[0], 1.0f, 1.5f);
        return parent;
    }

    void RecolorArrow(Transform arrow, Material m)
    {
        for (int i = 0; i < arrow.childCount; i++)
            arrow.GetChild(i).GetComponent<Renderer>().sharedMaterial = m;
    }

    void ReleaseNote(Note n)
    {
        if (n.tr == null) return;
        n.tr.gameObject.SetActive(false);
        pool.Push(n.tr);
    }

    // ---------------------------------------------------------------- notes update
    void UpdateNotes(float dt)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.dead) continue;
            float rem = n.hitTime - songTime;
            float z = Mathf.Lerp(HIT_Z, FAR_Z, rem / TRAVEL);
            n.tr.position = new Vector3(0f, NOTE_Y, z);
            // gentle bob so arrows feel alive; overdrive spins them a touch
            if (overdrive) { n.spin += dt * 90f; n.tr.rotation = Quaternion.Euler(0f, DirYaw(n.dir), 0f) * Quaternion.Euler(0f, 0f, Mathf.Sin(n.spin * Mathf.Deg2Rad) * 6f); }
            if (rem < -PASS_W && !n.counted) Miss(n);
        }
    }

    // ---------------------------------------------------------------- flick resolution
    void Flick(Dir dir)
    {
        compassFlash[(int)dir] = 1f;

        // nearest un-counted note within the commit window (any direction)
        Note best = null; float bestAbs = float.MaxValue;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.dead || n.counted) continue;
            float a = Mathf.Abs(n.hitTime - songTime);
            if (a < bestAbs) { bestAbs = a; best = n; }
        }

        if (best != null && bestAbs <= COMMIT_W)
        {
            if (best.dir == dir) RegisterHit(best, bestAbs <= GREAT_W);
            else Wrong(best);
            return;
        }

        // no note in the commit zone -> harmless whiff (soft tick, no penalty)
        Juice.Blip(300f + (int)dir * 40f, 0.045f, 0.09f);
    }

    Note NearestCommit()
    {
        Note best = null; float bestAbs = float.MaxValue;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.dead || n.counted) continue;
            float a = Mathf.Abs(n.hitTime - songTime);
            if (a < bestAbs) { bestAbs = a; best = n; }
        }
        return (best != null && bestAbs <= COMMIT_W) ? best : null;
    }

    void RegisterHit(Note n, bool great)
    {
        n.dead = true; n.counted = true; ReleaseNote(n);
        combo++; if (combo > maxCombo) maxCombo = combo;
        int mult = 1 + Mathf.Min(combo, 80) / 10;   // 1..9
        float baseP = great ? 120f : 60f;
        if (n.big) baseP *= 2f;
        int pts = Mathf.RoundToInt(baseP * mult * (overdrive ? 2f : 1f));
        score += pts;
        health = Mathf.Clamp01(health + (great ? HP_GREAT : HP_GOOD));

        Vector3 fx = new Vector3(0f, NOTE_Y, HIT_Z);
        if (great)
        {
            perfectCount++;
            // pentatonic chain: climb the ladder with the combo -> a melody
            int step = Mathf.Clamp(combo - 1, 0, Penta.Length - 1);
            Juice.Blip(Penta[step], 0.09f, n.big ? 0.42f : 0.32f);
            Juice.Pop(fx, DirCol[(int)n.dir], n.big ? 12 : 7);
        }
        else
        {
            goodCount++;
            Juice.Blip(392f, 0.07f, 0.24f);
        }
        if (n.big) Juice.Shake(0.16f);
        comboPunch = 1f;

        ShowJudge(n.big ? (great ? "PERFECT!" : "GOOD!") : (great ? "PERFECT" : "GOOD"),
                  great ? new Color(1f, 0.95f, 0.4f) : new Color(0.6f, 0.95f, 1f));
        if (combo > 0 && combo % 20 == 0) { Juice.Score(fx); odFlash = 1f; }
    }

    void Wrong(Note n)
    {
        // committed to the wrong direction while a note was in the zone
        combo = 0; wrongCount++;
        health = Mathf.Clamp01(health - HP_WRONG);
        lowHpPulse = 1f;
        Juice.Blip(120f, 0.14f, 0.4f); Juice.Shake(0.12f);
        ShowJudge("WRONG", new Color(1f, 0.5f, 0.4f));
    }

    void Miss(Note n)
    {
        n.dead = true; n.counted = true; ReleaseNote(n);
        combo = 0; missCount++;
        health = Mathf.Clamp01(health - HP_MISS);
        lowHpPulse = 1f;
        Juice.Hit();
        ShowJudge("MISS", new Color(1f, 0.4f, 0.45f));
    }

    void ShowJudge(string s, Color c) { judgeText.text = s; judgeColor = c; judgeTimer = 0.5f; judgeScale = 1f; }

    // ---------------------------------------------------------------- attract autopilot (never dies)
    void AttractPlay(float dt)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.dead || n.counted) continue;
            if (n.hitTime - songTime <= 0f)
            {
                compassFlash[(int)n.dir] = 1f;
                RegisterHit(n, true);
            }
        }
    }

    // ---------------------------------------------------------------- game over
    void GameOver()
    {
        state = State.Over;
        if (score > best) { best = score; PlayerPrefs.SetInt("vbeat_best", best); PlayerPrefs.Save(); }
        Juice.Lose();
        comboText.text = ""; judgeText.text = ""; hint.text = "";
        hudScore.gameObject.SetActive(false); hudInfo.gameObject.SetActive(false);
        banner.text = "GAME OVER\n\nSCORE  " + score + "\nMAX COMBO  " + maxCombo +
                      "\nACCURACY  " + Accuracy().ToString("0.0") + "%\nBEST  " + best + "\n\nTAP / R  to retry";
    }

    float Accuracy()
    {
        float tot = perfectCount + goodCount + missCount + wrongCount;
        if (tot < 1f) return 100f;
        return (perfectCount + goodCount * 0.5f) / tot * 100f;
    }

    // ---------------------------------------------------------------- rungs
    void UpdateRungs(float dt)
    {
        float move = (state == State.Playing) ? Speed * dt : Speed * dt * 0.15f;
        float rungSpacing = Speed * BeatDur;
        float total = rungs.Count * rungSpacing;
        for (int i = 0; i < rungs.Count; i++)
        {
            var p = rungs[i].position; p.z -= move;
            if (p.z < PAST_Z) p.z += total;
            rungs[i].position = p;
        }
    }

    // ---------------------------------------------------------------- camera + hud
    void UpdateCameraAndHud(float dt)
    {
        if (camComp == null) return;
        AdjustHud();
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        float zoom = Mathf.Clamp(0.82f / aspect, 1.0f, 2.3f);
        Vector3 want = new Vector3(0f, 7.8f * zoom, -12.6f * zoom);
        cam.position = Vector3.SmoothDamp(cam.position, want, ref camVel, 0.15f);
        cam.rotation = Quaternion.Euler(Mathf.Lerp(26f, 32f, Mathf.InverseLerp(1f, 2.3f, zoom)), 0f, 0f);
    }

    // ---------------------------------------------------------------- fx
    void UpdateFx(float dt)
    {
        // hit ring pulses on the beat
        float hb = 1.1f + beatPulse * 1.2f + odFlash * 1.4f;
        SetEmi(hitRingMat, new Color(1f, 1f, 1f), hb);
        float rs = 3.0f * (1f + beatPulse * 0.05f);
        hitRing.localScale = new Vector3(rs, 0.03f, rs);

        // compass arms flash toward the last flicked direction
        for (int i = 0; i < 4; i++)
        {
            compassFlash[i] = Mathf.Max(0f, compassFlash[i] - dt * 4f);
            SetEmi(compassMat[i], DirCol[i], 0.35f + compassFlash[i] * 2.4f);
        }

        // combo text
        comboPunch = Mathf.Max(0f, comboPunch - dt * 2.5f);
        odFlash = Mathf.Max(0f, odFlash - dt * 1.6f);
        if (combo >= 3 && state == State.Playing)
        {
            comboText.text = (overdrive ? "OVERDRIVE  x" : "COMBO  x") + combo;
            comboText.color = overdrive ? new Color(1f, 0.6f, 0.4f) : new Color(1f, 0.9f, 0.4f);
            comboText.characterSize = ((hudPortrait ? 0.066f : 0.11f) + comboPunch * 0.04f) * hudScale;
        }
        else comboText.text = "";

        if (state == State.Playing && (score > 0 || songTime > 6f)) hint.text = "";

        // judge popup fade + pop
        if (judgeTimer > 0f)
        {
            judgeTimer -= dt;
            judgeScale = Mathf.Lerp(judgeScale, 1.15f, dt * 6f);
            judgeText.characterSize = (hudPortrait ? 0.062f : 0.085f) * hudScale * judgeScale;
            var c = judgeColor; c.a = Mathf.Clamp01(judgeTimer / 0.5f); judgeText.color = c;
            if (judgeTimer <= 0f) judgeText.text = "";
        }

        // screen tint: overdrive warm glow, or low-health red
        lowHpPulse = Mathf.Max(0f, lowHpPulse - dt * 1.8f);
        float odA = (overdrive && state == State.Playing) ? 0.09f + odFlash * 0.12f : 0f;
        float redA;
        if (state == State.Playing && health < 0.3f) redA = (0.3f - health) * 0.6f + lowHpPulse * 0.18f;
        else redA = lowHpPulse * 0.18f;
        if (redA > odA) SetTint(new Color(1f, 0.15f, 0.2f, redA));
        else SetTint(new Color(1f, 0.6f, 0.15f, odA));

        if (showDbg && dbg)
        {
            Note nn = NearestAny(out float ndt);
            dbg.text = string.Format(
                "fps {0:00}  state {1}  song {2:0.0}  lvl {3}\nnotes {4}  pool {5}  attract {6}\ncombo {7} max {8} mult {9}  OD {10}\nhp {11:0.00}  P {12} G {13} MISS {14} WRONG {15}\nacc {16:0.0}%  nearestDt {17:0.000}  nearestDir {18}",
                fps, state, songTime, level, notes.Count, pool.Count, attract,
                combo, maxCombo, 1 + Mathf.Min(combo, 80) / 10, overdrive,
                health, perfectCount, goodCount, missCount, wrongCount, Accuracy(), ndt,
                nn != null ? nn.dir.ToString() : "-");
        }
    }

    Note NearestAny(out float adt)
    {
        Note b = null; float ba = float.MaxValue;
        for (int i = 0; i < notes.Count; i++)
        {
            if (notes[i].dead || notes[i].counted) continue;
            float a = Mathf.Abs(notes[i].hitTime - songTime);
            if (a < ba) { ba = a; b = notes[i]; }
        }
        adt = b != null ? (b.hitTime - songTime) : 0f;
        return b;
    }

    static void SetEmi(Material m, Color c, float emi)
    {
        if (m == null) return;
        if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", c * emi);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score;
        if (hudInfo)  hudInfo.text  = "LV " + level + "\nACC " + Accuracy().ToString("0") + "%\nBEST " + best;
    }
}
