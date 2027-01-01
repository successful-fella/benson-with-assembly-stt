import Foundation

/// AssemblyAI STT 3.7 Realtime Agent over `wss://streaming.assemblyai.com/v3/ws`.
/// Open only while a voice session is active; send Terminate and close as soon as the job ends.
enum AssemblyAIRealtime {
    static let endpoint = "wss://streaming.assemblyai.com/v3/ws"
    static let speechModel = "assemblyai-stt-3-7-realtime-agent"
    static let defaultSampleRate = 16_000

    enum Mode: String, CaseIterable, Identifiable, Sendable {
        case balanced
        case minLatency = "min_latency"
        case maxAccuracy = "max_accuracy"

        var id: String { rawValue }

        var title: String {
            switch self {
            case .balanced: return "Balanced"
            case .minLatency: return "Lowest latency"
            case .maxAccuracy: return "Highest accuracy"
            }
        }

        var detail: String {
            switch self {
            case .balanced: return "Strong all-around voice agent performance."
            case .minLatency: return "Fast confirmations and short replies."
            case .maxAccuracy: return "A little more delay when accuracy matters most."
            }
        }

        static let defaultsKey = "jarvis.assemblyAiMode"
    }

    enum EventKind: Sendable {
        case begin
        case speechStarted
        case turn
        case termination
        case unknown
    }

    struct SessionEvent: Sendable {
        var kind: EventKind
        var transcript: String = ""
        var endOfTurn: Bool = false
        var sessionId: String? = nil
        var languageCode: String? = nil
        var rawType: String? = nil
    }

    /// Builds the v3 WebSocket URL. Omitting `language_codes` enables native code-switching across 32 languages.
    static func buildURL(
        mode: Mode = .balanced,
        sampleRate: Int = defaultSampleRate,
        languageDetection: Bool = true,
        endpoint: String = endpoint
    ) -> URL {
        var items: [URLQueryItem] = [
            URLQueryItem(name: "sample_rate", value: String(max(8_000, sampleRate))),
            URLQueryItem(name: "speech_model", value: speechModel),
            URLQueryItem(name: "mode", value: mode.rawValue),
        ]
        if languageDetection {
            items.append(URLQueryItem(name: "language_detection", value: "true"))
        }
        var components = URLComponents(string: endpoint)!
        components.queryItems = items
        return components.url!
    }

    static func parseEvent(_ json: String) -> SessionEvent? {
        guard let data = json.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let type = obj["type"] as? String else { return nil }
        switch type {
        case "Begin":
            return SessionEvent(kind: .begin, sessionId: obj["id"] as? String)
        case "SpeechStarted":
            return SessionEvent(kind: .speechStarted)
        case "Turn":
            return SessionEvent(
                kind: .turn,
                transcript: obj["transcript"] as? String ?? "",
                endOfTurn: obj["end_of_turn"] as? Bool ?? false,
                languageCode: obj["language_code"] as? String
            )
        case "Termination":
            return SessionEvent(kind: .termination)
        default:
            return SessionEvent(kind: .unknown, rawType: type)
        }
    }
}
