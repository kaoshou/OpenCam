// SPDX-License-Identifier: AGPL-3.0-or-later
import AVFoundation
import CoreAudio
import Darwin
import Foundation

enum MicrophoneHelperError: LocalizedError {
    case invalidArguments(String)
    case permissionDenied
    case invalidInputFormat
    case conversionFailed(String)

    var errorDescription: String? {
        switch self {
        case .invalidArguments(let message):
            return message
        case .permissionDenied:
            return "Microphone access was denied"
        case .invalidInputFormat:
            return "The selected microphone returned an unsupported audio format"
        case .conversionFailed(let message):
            return "Unable to convert microphone samples: \(message)"
        }
    }
}

// Use CoreAudio UIDs end to end. Enumerating inputs never opens an input stream.
struct InputEndpoint: Encodable {
    let id: String
    let name: String
    let object: AudioDeviceID
    enum CodingKeys: String, CodingKey { case id, name }

    static func inputs() -> [InputEndpoint] {
        let system = AudioObjectID(kAudioObjectSystemObject)
        var list = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        let stride = MemoryLayout<AudioDeviceID>.stride
        guard AudioObjectGetPropertyDataSize(system, &list, 0, nil, &size) == noErr,
              size > 0, size <= 65536, Int(size) % stride == 0 else { return [] }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / stride)
        guard AudioObjectGetPropertyData(system, &list, 0, nil, &size, &ids) == noErr else { return [] }
        return ids.prefix(Int(size) / stride).compactMap { device in
            var streams = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams,
                mScope: kAudioDevicePropertyScopeInput, mElement: kAudioObjectPropertyElementMain)
            var bytes: UInt32 = 0
            guard AudioObjectGetPropertyDataSize(device, &streams, 0, nil, &bytes) == noErr,
                  bytes > 0 else { return nil }
            func read(_ selector: AudioObjectPropertySelector) -> String? {
                var address = AudioObjectPropertyAddress(mSelector: selector,
                    mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
                var value: Unmanaged<CFString>?
                var length = UInt32(MemoryLayout.size(ofValue: value))
                guard AudioObjectGetPropertyData(device, &address, 0, nil, &length, &value) == noErr,
                      let result = value?.takeRetainedValue() else { return nil }
                return result as String
            }
            guard let uid = read(kAudioDevicePropertyDeviceUID), !uid.isEmpty,
                  let name = read(kAudioObjectPropertyName), !name.isEmpty else { return nil }
            return InputEndpoint(id: uid, name: name, object: device)
        }
    }
}

struct MicrophoneOptions {
    let uid: String?
    static func parse(_ arguments: [String]) throws -> MicrophoneOptions {
        if arguments == ["--stdout"] { return MicrophoneOptions(uid: nil) }
        guard arguments.count == 3, arguments[0] == "--stdout",
              arguments[1] == "--input-uid", !arguments[2].isEmpty else {
            throw MicrophoneHelperError.invalidArguments("Expected --stdout [--input-uid UID]")
        }
        return MicrophoneOptions(uid: arguments[2])
    }
}

final class LevelReporter {
    private let lock = NSLock()
    private var latest: (rms: Double, peak: Double, at: TimeInterval)?
    private var timer: DispatchSourceTimer?

    func observe(_ bytes: UnsafeMutableRawPointer, count: Int) {
        let sampleCount = count / MemoryLayout<Int16>.size
        guard sampleCount > 0 else { return }
        let samples = bytes.assumingMemoryBound(to: Int16.self)
        var sum = 0.0
        var peak = 0.0
        var measured = 0
        let stride = sampleCount <= 16 ? 1 : 16
        for index in Swift.stride(from: 0, to: sampleCount, by: stride) {
            let magnitude = abs(Double(samples[index])) / 32768.0
            sum += magnitude * magnitude
            peak = max(peak, magnitude)
            measured += 1
        }
        let rms = normalize(sqrt(sum / Double(measured)))
        lock.lock()
        latest = (rms, normalize(peak), ProcessInfo.processInfo.systemUptime)
        lock.unlock()
    }

    func start() {
        let source = DispatchSource.makeTimerSource(queue: .global(qos: .utility))
        source.schedule(deadline: .now() + .milliseconds(200), repeating: .milliseconds(200))
        source.setEventHandler { [weak self] in
            guard let self else { return }
            self.lock.lock()
            let value = self.latest
            self.lock.unlock()
            if let value, ProcessInfo.processInfo.systemUptime - value.at <= 0.5 {
                writeStderr(String(format: "LEVEL rms=%.4f peak=%.4f", value.rms, value.peak))
            }
        }
        timer = source
        source.resume()
    }

    func stop() {
        timer?.cancel()
        timer = nil
        lock.lock()
        latest = nil
        lock.unlock()
    }

    private func normalize(_ amplitude: Double) -> Double {
        guard amplitude > 0 else { return 0 }
        return min(1, max(0, (20 * log10(amplitude) + 60) / 60))
    }
}

final class MicrophonePCMWriter {
    private let targetFormat = AVAudioFormat(
        commonFormat: .pcmFormatInt16,
        sampleRate: 48_000,
        channels: 1,
        interleaved: true)!
    private var sourceFormat: AVAudioFormat?
    private var converter: AVAudioConverter?
    private var fifoHandle: FileHandle? = FileHandle.standardOutput
    let levelReporter = LevelReporter()

    init() {}

    func write(_ input: AVAudioPCMBuffer) throws {
        if sourceFormat == nil || !sourceFormat!.isEqual(input.format) {
            sourceFormat = input.format
            converter = AVAudioConverter(
                from: input.format,
                to: targetFormat)
        }

        guard let converter else {
            throw MicrophoneHelperError.conversionFailed(
                "AVAudioConverter creation failed")
        }

        let ratio = targetFormat.sampleRate / input.format.sampleRate
        let capacity = AVAudioFrameCount(
            ceil(Double(input.frameLength) * ratio) + 32)
        guard let output = AVAudioPCMBuffer(
            pcmFormat: targetFormat,
            frameCapacity: capacity) else {
            throw MicrophoneHelperError.invalidInputFormat
        }

        var suppliedInput = false
        var conversionError: NSError?
        let status = converter.convert(to: output, error: &conversionError) {
            _, outputStatus in
            if suppliedInput {
                outputStatus.pointee = .noDataNow
                return nil
            }
            suppliedInput = true
            outputStatus.pointee = .haveData
            return input
        }

        guard status != .error, conversionError == nil else {
            throw MicrophoneHelperError.conversionFailed(
                conversionError?.localizedDescription ?? "unknown error")
        }

        guard output.frameLength > 0 else { return }
        guard let fifoHandle else { return }

        let audioBuffer = output.audioBufferList.pointee.mBuffers
        guard let bytes = audioBuffer.mData else { return }
        try fifoHandle.write(contentsOf: Data(
            bytes: bytes,
            count: Int(audioBuffer.mDataByteSize)))
        levelReporter.observe(bytes, count: Int(audioBuffer.mDataByteSize))
    }

    func close() {
        levelReporter.stop()
        try? fifoHandle?.close()
        fifoHandle = nil
    }
}

final class MicrophoneCapture {
    private let engine = AVAudioEngine()
    private let writer: MicrophonePCMWriter
    private var tapInstalled = false

    private let uid: String?

    init(options: MicrophoneOptions) {
        uid = options.uid
        writer = MicrophonePCMWriter()
    }

    func start() async throws {
        guard await requestMicrophonePermission() else {
            throw MicrophoneHelperError.permissionDenied
        }

        let inputNode = engine.inputNode
        if let uid {
            let matches = InputEndpoint.inputs().filter { $0.id == uid }
            guard matches.count == 1 else {
                throw MicrophoneHelperError.invalidArguments("Selected microphone unavailable")
            }
            try inputNode.auAudioUnit.setDeviceID(matches[0].object)
            guard inputNode.auAudioUnit.deviceID == matches[0].object else {
                throw MicrophoneHelperError.invalidArguments("Microphone selection not confirmed")
            }
        }
        let inputFormat = inputNode.outputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0,
              inputFormat.channelCount > 0 else {
            throw MicrophoneHelperError.invalidInputFormat
        }

        inputNode.installTap(
            onBus: 0,
            bufferSize: 1_024,
            format: nil) { [writer] buffer, _ in
                do {
                    try writer.write(buffer)
                } catch {
                    writeErrorAndExit(error, code: 4)
                }
            }
        tapInstalled = true

        engine.prepare()
        try engine.start()
        writer.levelReporter.start()
    }

    func stop() {
        if tapInstalled {
            engine.inputNode.removeTap(onBus: 0)
            tapInstalled = false
        }
        engine.stop()
        writer.close()
    }

    private func requestMicrophonePermission() async -> Bool {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized:
            return true
        case .notDetermined:
            return await withCheckedContinuation { continuation in
                AVCaptureDevice.requestAccess(for: .audio) { granted in
                    continuation.resume(returning: granted)
                }
            }
        default:
            return false
        }
    }
}

func writeStderr(_ line: String) {
    FileHandle.standardError.write(Data((line + "\n").utf8))
}

func writeErrorAndExit(_ error: Error, code: Int32) -> Never {
    writeStderr("ERROR \(error.localizedDescription)")
    exit(code)
}

do {
    if Array(CommandLine.arguments.dropFirst()) == ["--list-inputs"] {
        try FileHandle.standardOutput.write(contentsOf: JSONEncoder().encode(InputEndpoint.inputs()))
        exit(0)
    }
    let options = try MicrophoneOptions.parse(
        Array(CommandLine.arguments.dropFirst()))
    let capture = MicrophoneCapture(options: options)

    signal(SIGINT, SIG_IGN)
    signal(SIGTERM, SIG_IGN)
    let interruptSource = DispatchSource.makeSignalSource(
        signal: SIGINT,
        queue: .main)
    let terminationSource = DispatchSource.makeSignalSource(
        signal: SIGTERM,
        queue: .main)
    let stopHandler: @Sendable () -> Void = {
        capture.stop()
        exit(0)
    }
    interruptSource.setEventHandler(handler: stopHandler)
    terminationSource.setEventHandler(handler: stopHandler)
    interruptSource.resume()
    terminationSource.resume()

    Task {
        do {
            try await capture.start()
            writeStderr("READY sample-rate=48000 channels=1 format=s16le")
        } catch {
            writeErrorAndExit(error, code: 3)
        }
    }

    RunLoop.main.run()
} catch {
    writeErrorAndExit(error, code: 2)
}
