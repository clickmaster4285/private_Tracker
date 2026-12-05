# ScreenGuard AI v3.1 — Architecture & App Integration Diagrams

## 1. Frame Processing Pipeline (4-Class Multi-Gadget + Primary Face Lock)

```mermaid
flowchart TD
    CAM["Webcam / Host App BGR Frame"] --> S1["Stage 1: detector_model.onnx (640x640, ONNX)<br/>0: face | 1: phone | 2: wristwatch | 3: earbuds"]
    CAM --> YN["yunet.onnx (640x360 fixed)<br/>+ sface_model.onnx 128-D Re-ID"]
    CAM --> POSE["pose_model.onnx (480px)<br/>17 Keypoints"]

    YN --> P01["PrimaryFaceTracker (P01)<br/>0.38 Cosine + 2-Hit Re-ID<br/>PRESENT / ABSENT Session Timers"]

    S1 -->|0: face| GEOM["Face Geometry Merge"]
    S1 -->|1: phone| RESCUE["Forearm-Segment Smartwatch Rescue"]
    S1 -->|2: wristwatch| W_MERGE["Watch Detections"]
    S1 -->|3: earbuds| EB_GATE["Earbuds StreakGate (3/3)<br/>Detection-Only Alert"]

    POSE --> RESCUE
    POSE --> WZOOM["P01 Pose Wrist-Zoom Assist (224x224 -> 320px)<br/>Only if full-frame misses watch"]
    WZOOM --> W_MERGE
    RESCUE -->|Small square on strap| W_MERGE
    RESCUE -->|Real phone| MVETO["On-Demand mouse_model.onnx (COCO)<br/>0ms when no phone present"]

    MVETO -->|Mouse| SAFE["SAFE: MOUSE"]
    MVETO -->|Phone| S2["Stage 2 Spatial Safe Rules<br/>DESK REST / EAR CALL"]
    GEOM --> S2
    S2 -->|Safe| SAFE2["SAFE: DESK / EAR CALL"]
    S2 -->|Candidate| S3["Stage 3: fusion_model.onnx + fusion_config.json<br/>ConvNeXt-Tiny (224x224) + 14-D Pose MLP"]
    POSE --> S3

    S3 -->|p >= tau| PH_GATE["Phone Capture StreakGate (3/3)"]
    W_MERGE --> W_GATE["Wristwatch StreakGate (2/5)<br/>Detection-Only Alert"]

    PH_GATE --> OUT["SessionRecorder & Event Bus<br/>HUD + MP4 + Pre/Post Clips + Snapshots<br/>alerts_log.csv + events.jsonl + WS"]
    W_GATE --> OUT
    EB_GATE --> OUT
    P01 --> OUT
```

## 2. Host App Integration Modes (REST/WebSocket Microservice)

```mermaid
sequenceDiagram
    participant App as Existing Host App
    participant API as ScreenGuard v3.1 API (127.0.0.1:8765)
    participant Eng as ScreenGuardEngine

    App->>API: GET /health
    API-->>App: {ok: true, version: "3.1.0", classes: 4}
    App->>API: WS /ws/events (subscribe)

    loop Each Webcam Frame (5-15 FPS)
        App->>API: POST /analyze_frame (JPEG bytes)
        API->>Eng: process_frame(frame_bgr)
        Eng-->>API: (annotated_bgr, status_json)
        API-->>App: JSON {session_state, alert_active, active_alerts, detections, ...}
        opt Alert or Presence Change
            API-->>App: WS push {event: "WRISTWATCH_ALERT" | "EARBUDS_ALERT" | "PHONE_CAPTURE_ALERT"}
        end
    end

    opt Runtime Policy Toggle
        App->>API: POST /config/alerts {watch_enabled: true, earbuds_enabled: true}
        API-->>App: {ok: true, config: {...}}
    end
```
