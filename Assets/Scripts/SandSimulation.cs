using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.InputSystem;

public sealed class SandSimulation : MonoBehaviour
{
    private enum Cell { Empty, Sand, Water, Stone, Lava}

    [SerializeField] private ComputeShader simulation;
    [SerializeField, Range(64, 1024)] private int width = 320;
    [SerializeField, Range(64, 1024)] private int height = 192;
    [SerializeField, Range(1, 120)] private int stepsPerSecond = 45;
    [SerializeField, Range(1, 24)] private int brushRadius = 5;

    private ComputeShader runtimeShader;
    private RenderTexture current;
    private RenderTexture next;
    private RenderTexture proposals;
    private RenderTexture winners;
    private RenderTexture view;

    private int paintKernel;
    private int proposeKernel;
    private int resolveKernel;
    private int clearKernel;
    private int pushKernel;
    private int renderKernel;
    private int reactKernel;

    private int tick;
    private float elapsed;
    private bool paused;
    private Cell brush = Cell.Sand;
    private Cell previousMaterial;
    private Vector2Int? previousCell;

    private void OnEnable()
    {
        if (simulation == null || !SystemInfo.supportsComputeShaders ||
            !SystemInfo.IsFormatSupported(GraphicsFormat.R32_UInt, GraphicsFormatUsage.LoadStore))
        {
            Debug.LogError("La simulation requiert un compute shader et des textures entieres sur le GPU.", this);
            enabled = false;
            return;
        }

        runtimeShader = Instantiate(simulation);
        paintKernel = runtimeShader.FindKernel("Paint");
        proposeKernel = runtimeShader.FindKernel("Propose");
        resolveKernel = runtimeShader.FindKernel("Resolve");
        clearKernel = runtimeShader.FindKernel("Clear");
        pushKernel = runtimeShader.FindKernel("Push");
        renderKernel = runtimeShader.FindKernel("Render");
        reactKernel = runtimeShader.FindKernel("React");

        current = CreateTexture(GraphicsFormat.R32_UInt);
        next = CreateTexture(GraphicsFormat.R32_UInt);
        proposals = CreateTexture(GraphicsFormat.R32_UInt);
        winners = CreateTexture(GraphicsFormat.R32_UInt);
        view = CreateTexture(GraphicsFormat.R8G8B8A8_UNorm);

        runtimeShader.SetInts("size", width, height);
        ResetBoard();
    }

    private RenderTexture CreateTexture(GraphicsFormat format)
    {
        var texture = new RenderTexture(width, height, 0, format)
        {
            enableRandomWrite = true,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        texture.Create();
        return texture;
    }

    private void Update()
    {
        var keyboard = Keyboard.current;
        if (keyboard != null)
        {
            if (keyboard.digit1Key.wasPressedThisFrame) brush = Cell.Sand;
            if (keyboard.digit2Key.wasPressedThisFrame) brush = Cell.Water;
            if (keyboard.digit3Key.wasPressedThisFrame) brush = Cell.Stone;
            if (keyboard.digit4Key.wasPressedThisFrame) brush = Cell.Empty;
            if (keyboard.digit5Key.wasPressedThisFrame) brush = Cell.Lava;
            if (keyboard.spaceKey.wasPressedThisFrame) paused = !paused;
            if (keyboard.rKey.wasPressedThisFrame) ResetBoard();
        }

        ReadBrush();
        if (paused)
            return;

        // limite le rattrapage si une image prend du retard
        float interval = 1f / Mathf.Max(1, stepsPerSecond);
        elapsed = Mathf.Min(elapsed + Time.unscaledDeltaTime, interval * 4);
        while (elapsed >= interval)
        {
            Step();
            elapsed -= interval;
        }
    }

    private void ResetBoard()
    {
        elapsed = 0;
        tick = 0;
        previousCell = null;
        runtimeShader.SetInt("reset", 1);
        runtimeShader.SetInts("brushOrigin", 0, 0);
        runtimeShader.SetTexture(paintKernel, "painted", current);
        runtimeShader.SetTexture(paintKernel, "view", view);
        Dispatch(paintKernel, width, height);
    }

    private void Step()
    {
        runtimeShader.SetInt("tick", tick++);
        
        runtimeShader.SetTexture(reactKernel, "current", current);
        runtimeShader.SetTexture(reactKernel, "next", next);
        Dispatch(reactKernel, width, height);
        (current, next) = (next, current);
        
        //chaque particule choisit une direction candidate
        runtimeShader.SetTexture(proposeKernel, "current", current);
        runtimeShader.SetTexture(proposeKernel, "proposals", proposals);
        Dispatch(proposeKernel, width, height);

        //chaque case vide arbitre le seul gagnant autorise a entrer
        runtimeShader.SetTexture(resolveKernel, "current", current);
        runtimeShader.SetTexture(resolveKernel, "moves", proposals);
        runtimeShader.SetTexture(resolveKernel, "winners", winners);
        Dispatch(resolveKernel, width, height);

        //remet la grille de destination a vide
        runtimeShader.SetTexture(clearKernel, "next", next);
        Dispatch(clearKernel, width, height);

        //chaque particule ecrit son etat a sa position finale (destination ou sur place)
        runtimeShader.SetTexture(pushKernel, "current", current);
        runtimeShader.SetTexture(pushKernel, "moves", proposals);
        runtimeShader.SetTexture(pushKernel, "winners", winners);
        runtimeShader.SetTexture(pushKernel, "next", next);
        Dispatch(pushKernel, width, height);

        //met a jour la texture d'affichage
        runtimeShader.SetTexture(renderKernel, "current", next);
        runtimeShader.SetTexture(renderKernel, "view", view);
        Dispatch(renderKernel, width, height);

        (current, next) = (next, current);
    }

    private void ReadBrush()
    {
        var mouse = Mouse.current;
        if (mouse == null || (!mouse.leftButton.isPressed && !mouse.rightButton.isPressed))
        {
            previousCell = null;
            return;
        }

        Rect board = BoardRect();
        Vector2 cursor = mouse.position.ReadValue();
        cursor.y = Screen.height - cursor.y;
        if (!board.Contains(cursor))
        {
            previousCell = null;
            return;
        }

        var end = new Vector2Int(
            Mathf.Clamp((int)((cursor.x - board.x) * width / board.width), 0, width - 1),
            Mathf.Clamp((int)((board.yMax - cursor.y) * height / board.height), 0, height - 1));
        Cell material = mouse.rightButton.isPressed ? Cell.Empty : brush;
        Vector2Int start = material == previousMaterial ? previousCell ?? end : end;
        Paint(start, end, material);
        previousCell = end;
        previousMaterial = material;
    }

    private void Paint(Vector2Int start, Vector2Int end, Cell material)
    {
        // lance le pinceau uniquement dans le rectangle touche
        int left = Mathf.Max(0, Mathf.Min(start.x, end.x) - brushRadius);
        int bottom = Mathf.Max(0, Mathf.Min(start.y, end.y) - brushRadius);
        int right = Mathf.Min(width - 1, Mathf.Max(start.x, end.x) + brushRadius);
        int top = Mathf.Min(height - 1, Mathf.Max(start.y, end.y) + brushRadius);

        runtimeShader.SetInt("reset", 0);
        runtimeShader.SetInt("material", (int)material);
        runtimeShader.SetInt("radius", brushRadius);
        runtimeShader.SetInts("brushStart", start.x, start.y);
        runtimeShader.SetInts("brushEnd", end.x, end.y);
        runtimeShader.SetInts("brushOrigin", left, bottom);
        runtimeShader.SetTexture(paintKernel, "painted", current);
        runtimeShader.SetTexture(paintKernel, "view", view);
        Dispatch(paintKernel, right - left + 1, top - bottom + 1);
    }

    private void Dispatch(int kernel, int columns, int rows)
    {
        runtimeShader.Dispatch(kernel, (columns + 7) / 8, (rows + 7) / 8, 1);
    }

    private Rect BoardRect()
    {
        const float header = 66;
        const float margin = 12;
        float scale = Mathf.Max(0, Mathf.Min((Screen.width - 2 * margin) / width,
            (Screen.height - header - margin) / height));
        float boardWidth = width * scale;
        float boardHeight = height * scale;
        return new Rect((Screen.width - boardWidth) / 2,
            header + (Screen.height - header - boardHeight) / 2, boardWidth, boardHeight);
    }

    private void OnGUI()
    {
        if (view == null || Event.current.type != EventType.Repaint)
            return;

        GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Texture2D.blackTexture, ScaleMode.StretchToFill, false);
        GUI.DrawTexture(BoardRect(), view);
        string selected = brush switch
        {
            Cell.Water => "Eau",
            Cell.Stone => "Obstacle",
            Cell.Empty => "Gomme",
            Cell.Sand => "Sable",
            Cell.Lava => "Lava",
        };
        GUI.Label(new Rect(12, 4, Screen.width - 24, 20),
            "1 Sable   2 Eau   3 Roche   4 Gomme   5 Lava    |   " + selected);
        GUI.Label(new Rect(12, 23, Screen.width - 24, 20),
            "Clic gauche : peindre   Clic droit : effacer");
        GUI.Label(new Rect(12, 42, Screen.width - 24, 20),
            "R : réinitialiser   Espace : " + (paused ? "reprendre" : "pause"));
    }

    private void OnDisable()
    {
        Release(current);
        Release(next);
        Release(proposals);
        Release(winners);
        Release(view);
        current = next = proposals = winners = view = null;
        if (runtimeShader != null)
            Destroy(runtimeShader);
        runtimeShader = null;
    }

    private static void Release(RenderTexture texture)
    {
        if (texture == null)
            return;

        texture.Release();
        Destroy(texture);
    }
}