import AVFoundation
import UIKit

/// Result of presenting the native iOS QR pairing scanner sheet.
enum QrScanOutcome: Equatable {
    case scanned(String)
    case cancelled
    case pasteLink
}

/// Abstracts the camera capture session so `QrScannerViewController` can be unit-tested on the
/// iOS Simulator where no physical camera exists.
protocol QrCaptureControlling: AnyObject {
    var onPayload: ((String) -> Void)? { get set }
    var onFailure: (() -> Void)? { get set }
    func attachPreview(to view: UIView)
    func updatePreviewLayout(in bounds: CGRect, interfaceOrientation: UIInterfaceOrientation?)
    func startRunning()
    func stopRunning()
}

/// Live `AVCaptureSession` + `AVCaptureMetadataOutput` controller for QR code detection.
final class AVFoundationQrCaptureController: NSObject, QrCaptureControlling, AVCaptureMetadataOutputObjectsDelegate {
    var onPayload: ((String) -> Void)?
    var onFailure: (() -> Void)?

    private let session = AVCaptureSession()
    private let sessionQueue = DispatchQueue(label: "com.musichoarder.qr-scanner.session")
    private let metadataQueue = DispatchQueue(label: "com.musichoarder.qr-scanner.metadata")
    private var previewLayer: AVCaptureVideoPreviewLayer?
    private var isConfigured = false
    private var configurationFailed = false

    func attachPreview(to view: UIView) {
        let layer = AVCaptureVideoPreviewLayer(session: session)
        layer.videoGravity = .resizeAspectFill
        layer.frame = view.bounds
        view.layer.insertSublayer(layer, at: 0)
        previewLayer = layer
    }

    func updatePreviewLayout(in bounds: CGRect, interfaceOrientation: UIInterfaceOrientation?) {
        previewLayer?.frame = bounds
        guard let connection = previewLayer?.connection, let orientation = interfaceOrientation else { return }
        if #available(iOS 17.0, *) {
            let angle: CGFloat
            switch orientation {
            case .landscapeLeft:
                angle = 180
            case .landscapeRight:
                angle = 0
            case .portraitUpsideDown:
                angle = 270
            default:
                angle = 90
            }
            if connection.isVideoRotationAngleSupported(angle) {
                connection.videoRotationAngle = angle
            }
        } else {
            let videoOrientation: AVCaptureVideoOrientation
            switch orientation {
            case .landscapeLeft:
                videoOrientation = .landscapeLeft
            case .landscapeRight:
                videoOrientation = .landscapeRight
            case .portraitUpsideDown:
                videoOrientation = .portraitUpsideDown
            default:
                videoOrientation = .portrait
            }
            if connection.isVideoOrientationSupported {
                connection.videoOrientation = videoOrientation
            }
        }
    }

    func startRunning() {
        sessionQueue.async { [weak self] in
            guard let self else { return }
            if !self.isConfigured {
                self.configureSessionLocked()
            }
            if self.configurationFailed {
                DispatchQueue.main.async { [weak self] in
                    self?.onFailure?()
                }
                return
            }
            if !self.session.isRunning {
                self.session.startRunning()
            }
        }
    }

    func stopRunning() {
        sessionQueue.async { [weak self] in
            guard let self else { return }
            if self.session.isRunning {
                self.session.stopRunning()
            }
        }
    }

    private func configureSessionLocked() {
        isConfigured = true
        session.beginConfiguration()
        defer { session.commitConfiguration() }

        guard let device = AVCaptureDevice.default(for: .video),
              let input = try? AVCaptureDeviceInput(device: device),
              session.canAddInput(input)
        else {
            configurationFailed = true
            return
        }
        session.addInput(input)

        let output = AVCaptureMetadataOutput()
        guard session.canAddOutput(output) else {
            configurationFailed = true
            return
        }
        session.addOutput(output)
        output.setMetadataObjectsDelegate(self, queue: metadataQueue)
        guard output.availableMetadataObjectTypes.contains(.qr) else {
            configurationFailed = true
            return
        }
        output.metadataObjectTypes = [.qr]
    }

    func metadataOutput(
        _ output: AVCaptureMetadataOutput,
        didOutput metadataObjects: [AVMetadataObject],
        from connection: AVCaptureConnection
    ) {
        for object in metadataObjects {
            guard let readable = object as? AVMetadataMachineReadableCodeObject,
                  readable.type == .qr,
                  let value = readable.stringValue
            else { continue }
            DispatchQueue.main.async { [weak self] in
                self?.onPayload?(value)
            }
            return
        }
    }
}

/// Native iOS dark sheet that previews the rear camera with a centered emerald QR framing guide,
/// a Close action, and a bottom tray action to paste a pairing link instead.
///
/// Intentionally omits an Objective-C class alias so Capacitor's plugin discovery only
/// lists `CAPBridgedPlugin` classes.
final class QrScannerViewController: UIViewController, UIAdaptivePresentationControllerDelegate {
    private let capture: QrCaptureControlling
    private let onComplete: (QrScanOutcome) -> Void
    private var didFinish = false
    private var lifecycleObservers: [NSObjectProtocol] = []

    // Exposed internally for unit tests to verify the sheet hierarchy without relying on private views.
    let titleLabel = UILabel()
    let closeButton = UIButton(type: .system)
    let instructionLabel = UILabel()
    let pasteLinkButton = UIButton(type: .system)
    let reticleView = QrReticleView()
    private let previewContainer = UIView()

    // Design palette matching the approved dark QR scanner mockup.
    private static let surfaceLowest = UIColor(red: 0x0D / 255.0, green: 0x0E / 255.0, blue: 0x12 / 255.0, alpha: 1)
    private static let surfaceContainer = UIColor(red: 0x1E / 255.0, green: 0x1F / 255.0, blue: 0x23 / 255.0, alpha: 0.78)
    private static let surfaceContainerHigh = UIColor(red: 0x29 / 255.0, green: 0x2A / 255.0, blue: 0x2E / 255.0, alpha: 0.92)
    private static let primaryAccent = UIColor(red: 0x4E / 255.0, green: 0xDE / 255.0, blue: 0xA3 / 255.0, alpha: 1)
    private static let primaryContainer = UIColor(red: 0x10 / 255.0, green: 0xB9 / 255.0, blue: 0x81 / 255.0, alpha: 1)
    private static let onSurface = UIColor(red: 0xE3 / 255.0, green: 0xE2 / 255.0, blue: 0xE7 / 255.0, alpha: 1)
    private static let outlineVariant = UIColor(red: 0x3C / 255.0, green: 0x4A / 255.0, blue: 0x42 / 255.0, alpha: 0.4)

    init(
        capture: QrCaptureControlling = AVFoundationQrCaptureController(),
        onComplete: @escaping (QrScanOutcome) -> Void
    ) {
        self.capture = capture
        self.onComplete = onComplete
        super.init(nibName: nil, bundle: nil)
        overrideUserInterfaceStyle = .dark
        modalPresentationStyle = .pageSheet
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    deinit {
        lifecycleObservers.forEach { NotificationCenter.default.removeObserver($0) }
        capture.stopRunning()
    }

    override var preferredStatusBarStyle: UIStatusBarStyle {
        .lightContent
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = Self.surfaceLowest
        presentationController?.delegate = self

        setupPreview()
        setupChrome()
        bindCaptureCallbacks()
        observeAppLifecycle()
    }

    override func viewWillAppear(_ animated: Bool) {
        super.viewWillAppear(animated)
        guard !didFinish else { return }
        capture.startRunning()
        reticleView.startPulseAnimationIfAllowed()
    }

    override func viewWillDisappear(_ animated: Bool) {
        super.viewWillDisappear(animated)
        capture.stopRunning()
        reticleView.stopPulseAnimation()
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        let orientation = view.window?.windowScene?.interfaceOrientation
        capture.updatePreviewLayout(in: previewContainer.bounds, interfaceOrientation: orientation)
    }

    // MARK: - UIAdaptivePresentationControllerDelegate

    func presentationControllerDidDismiss(_ presentationController: UIPresentationController) {
        capture.stopRunning()
        deliverOnce(.cancelled)
    }

    // MARK: - Actions & Testable Hooks

    @objc func handleCloseTapped() {
        finish(with: .cancelled)
    }

    @objc func handlePasteLinkTapped() {
        finish(with: .pasteLink)
    }

    func handleDetectedPayload(_ raw: String) {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, !didFinish else { return }
        UINotificationFeedbackGenerator().notificationOccurred(.success)
        finish(with: .scanned(trimmed))
    }

    func handleBackgrounded() {
        capture.stopRunning()
    }

    func handleForegrounded() {
        guard !didFinish, viewIfLoaded?.window != nil else { return }
        capture.startRunning()
    }

    private func finish(with outcome: QrScanOutcome) {
        guard !didFinish else { return }
        didFinish = true
        capture.stopRunning()
        reticleView.stopPulseAnimation()
        if presentingViewController != nil {
            dismiss(animated: true) { [onComplete] in
                onComplete(outcome)
            }
        } else {
            onComplete(outcome)
        }
    }

    private func deliverOnce(_ outcome: QrScanOutcome) {
        guard !didFinish else { return }
        didFinish = true
        onComplete(outcome)
    }

    // MARK: - Setup

    private func bindCaptureCallbacks() {
        capture.onPayload = { [weak self] payload in
            self?.handleDetectedPayload(payload)
        }
        capture.onFailure = { [weak self] in
            self?.finish(with: .cancelled)
        }
    }

    private func observeAppLifecycle() {
        let center = NotificationCenter.default
        lifecycleObservers = [
            center.addObserver(
                forName: UIApplication.willResignActiveNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                self?.handleBackgrounded()
            },
            center.addObserver(
                forName: UIApplication.didEnterBackgroundNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                self?.handleBackgrounded()
            },
            center.addObserver(
                forName: UIApplication.didBecomeActiveNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                self?.handleForegrounded()
            }
        ]
    }

    private func setupPreview() {
        previewContainer.translatesAutoresizingMaskIntoConstraints = false
        previewContainer.backgroundColor = Self.surfaceLowest
        view.addSubview(previewContainer)

        let scrim = UIView()
        scrim.translatesAutoresizingMaskIntoConstraints = false
        scrim.backgroundColor = Self.surfaceLowest.withAlphaComponent(0.35)
        scrim.isUserInteractionEnabled = false
        view.addSubview(scrim)

        NSLayoutConstraint.activate([
            previewContainer.topAnchor.constraint(equalTo: view.topAnchor),
            previewContainer.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            previewContainer.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            previewContainer.bottomAnchor.constraint(equalTo: view.bottomAnchor),

            scrim.topAnchor.constraint(equalTo: view.topAnchor),
            scrim.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            scrim.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            scrim.bottomAnchor.constraint(equalTo: view.bottomAnchor)
        ])

        capture.attachPreview(to: previewContainer)
    }

    private func setupChrome() {
        // Top frosted bar
        let headerBlur = UIVisualEffectView(effect: UIBlurEffect(style: .systemChromeMaterialDark))
        headerBlur.translatesAutoresizingMaskIntoConstraints = false
        headerBlur.contentView.backgroundColor = Self.surfaceContainer
        view.addSubview(headerBlur)

        let headerRow = UIView()
        headerRow.translatesAutoresizingMaskIntoConstraints = false
        headerBlur.contentView.addSubview(headerRow)

        let iconConfig = UIImage.SymbolConfiguration(pointSize: 20, weight: .medium)
        let qrIcon = UIImageView(image: UIImage(systemName: "qrcode.viewfinder", withConfiguration: iconConfig))
        qrIcon.translatesAutoresizingMaskIntoConstraints = false
        qrIcon.tintColor = Self.primaryAccent
        qrIcon.contentMode = .scaleAspectFit
        qrIcon.isAccessibilityElement = false

        titleLabel.translatesAutoresizingMaskIntoConstraints = false
        titleLabel.text = "Pair Device"
        titleLabel.font = .systemFont(ofSize: 17, weight: .semibold)
        titleLabel.textColor = Self.onSurface
        titleLabel.textAlignment = .center
        titleLabel.accessibilityTraits = .header

        closeButton.translatesAutoresizingMaskIntoConstraints = false
        closeButton.setTitle("Close", for: .normal)
        closeButton.setTitleColor(Self.primaryAccent, for: .normal)
        closeButton.titleLabel?.font = .systemFont(ofSize: 17, weight: .semibold)
        closeButton.contentHorizontalAlignment = .trailing
        closeButton.addTarget(self, action: #selector(handleCloseTapped), for: .touchUpInside)

        headerRow.addSubview(qrIcon)
        headerRow.addSubview(titleLabel)
        headerRow.addSubview(closeButton)

        // Centered QR reticle and instructions
        let centerStack = UIStackView()
        centerStack.translatesAutoresizingMaskIntoConstraints = false
        centerStack.axis = .vertical
        centerStack.alignment = .center
        centerStack.spacing = 24
        centerStack.isUserInteractionEnabled = false
        view.addSubview(centerStack)

        reticleView.translatesAutoresizingMaskIntoConstraints = false
        reticleView.strokeColor = Self.primaryContainer
        centerStack.addArrangedSubview(reticleView)

        instructionLabel.translatesAutoresizingMaskIntoConstraints = false
        instructionLabel.text = "Point your camera at the QR code in Settings -> Account -> Pair mobile app."
        instructionLabel.font = .systemFont(ofSize: 15, weight: .regular)
        instructionLabel.textColor = Self.onSurface
        instructionLabel.textAlignment = .center
        instructionLabel.numberOfLines = 0
        instructionLabel.layer.shadowColor = UIColor.black.cgColor
        instructionLabel.layer.shadowOpacity = 0.55
        instructionLabel.layer.shadowOffset = CGSize(width: 0, height: 1)
        instructionLabel.layer.shadowRadius = 2
        centerStack.addArrangedSubview(instructionLabel)

        // Bottom frosted tray with paste fallback
        let trayBlur = UIVisualEffectView(effect: UIBlurEffect(style: .systemChromeMaterialDark))
        trayBlur.translatesAutoresizingMaskIntoConstraints = false
        trayBlur.contentView.backgroundColor = Self.surfaceContainer
        trayBlur.clipsToBounds = true
        trayBlur.layer.cornerRadius = 24
        trayBlur.layer.maskedCorners = [.layerMinXMinYCorner, .layerMaxXMinYCorner]
        view.addSubview(trayBlur)

        let trayTopBorder = UIView()
        trayTopBorder.translatesAutoresizingMaskIntoConstraints = false
        trayTopBorder.backgroundColor = Self.outlineVariant
        trayBlur.contentView.addSubview(trayTopBorder)

        pasteLinkButton.translatesAutoresizingMaskIntoConstraints = false
        var buttonConfig = UIButton.Configuration.filled()
        buttonConfig.title = "Paste pairing link instead"
        buttonConfig.image = UIImage(
            systemName: "link",
            withConfiguration: UIImage.SymbolConfiguration(pointSize: 16, weight: .medium)
        )
        buttonConfig.imagePadding = 8
        buttonConfig.baseBackgroundColor = Self.surfaceContainerHigh
        buttonConfig.baseForegroundColor = Self.onSurface
        buttonConfig.cornerStyle = .capsule
        buttonConfig.contentInsets = NSDirectionalEdgeInsets(top: 14, leading: 20, bottom: 14, trailing: 20)
        buttonConfig.titleTextAttributesTransformer = UIConfigurationTextAttributesTransformer { incoming in
            var outgoing = incoming
            outgoing.font = .systemFont(ofSize: 15, weight: .medium)
            return outgoing
        }
        buttonConfig.imageColorTransformer = UIConfigurationColorTransformer { _ in
            Self.primaryAccent
        }
        pasteLinkButton.configuration = buttonConfig
        pasteLinkButton.layer.borderColor = Self.outlineVariant.cgColor
        pasteLinkButton.layer.borderWidth = 1
        pasteLinkButton.layer.cornerRadius = 25
        pasteLinkButton.clipsToBounds = true
        pasteLinkButton.addTarget(self, action: #selector(handlePasteLinkTapped), for: .touchUpInside)
        trayBlur.contentView.addSubview(pasteLinkButton)

        NSLayoutConstraint.activate([
            headerBlur.topAnchor.constraint(equalTo: view.topAnchor),
            headerBlur.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            headerBlur.trailingAnchor.constraint(equalTo: view.trailingAnchor),

            headerRow.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor, constant: 8),
            headerRow.leadingAnchor.constraint(equalTo: headerBlur.contentView.leadingAnchor, constant: 20),
            headerRow.trailingAnchor.constraint(equalTo: headerBlur.contentView.trailingAnchor, constant: -20),
            headerRow.bottomAnchor.constraint(equalTo: headerBlur.contentView.bottomAnchor, constant: -12),
            headerRow.heightAnchor.constraint(greaterThanOrEqualToConstant: 44),

            qrIcon.leadingAnchor.constraint(equalTo: headerRow.leadingAnchor),
            qrIcon.centerYAnchor.constraint(equalTo: headerRow.centerYAnchor),
            qrIcon.widthAnchor.constraint(equalToConstant: 24),
            qrIcon.heightAnchor.constraint(equalToConstant: 24),

            titleLabel.centerXAnchor.constraint(equalTo: headerRow.centerXAnchor),
            titleLabel.centerYAnchor.constraint(equalTo: headerRow.centerYAnchor),
            titleLabel.leadingAnchor.constraint(greaterThanOrEqualTo: qrIcon.trailingAnchor, constant: 12),

            closeButton.trailingAnchor.constraint(equalTo: headerRow.trailingAnchor),
            closeButton.centerYAnchor.constraint(equalTo: headerRow.centerYAnchor),
            closeButton.leadingAnchor.constraint(greaterThanOrEqualTo: titleLabel.trailingAnchor, constant: 12),
            closeButton.heightAnchor.constraint(greaterThanOrEqualToConstant: 44),

            centerStack.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            centerStack.centerYAnchor.constraint(equalTo: view.centerYAnchor, constant: -12),
            centerStack.leadingAnchor.constraint(greaterThanOrEqualTo: view.leadingAnchor, constant: 24),
            centerStack.trailingAnchor.constraint(lessThanOrEqualTo: view.trailingAnchor, constant: -24),

            reticleView.widthAnchor.constraint(equalToConstant: 240),
            reticleView.heightAnchor.constraint(equalToConstant: 240),
            instructionLabel.widthAnchor.constraint(lessThanOrEqualToConstant: 280),

            trayBlur.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            trayBlur.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            trayBlur.bottomAnchor.constraint(equalTo: view.bottomAnchor),

            trayTopBorder.topAnchor.constraint(equalTo: trayBlur.contentView.topAnchor),
            trayTopBorder.leadingAnchor.constraint(equalTo: trayBlur.contentView.leadingAnchor),
            trayTopBorder.trailingAnchor.constraint(equalTo: trayBlur.contentView.trailingAnchor),
            trayTopBorder.heightAnchor.constraint(equalToConstant: 1),

            pasteLinkButton.topAnchor.constraint(equalTo: trayBlur.contentView.topAnchor, constant: 20),
            pasteLinkButton.leadingAnchor.constraint(equalTo: trayBlur.contentView.leadingAnchor, constant: 20),
            pasteLinkButton.trailingAnchor.constraint(equalTo: trayBlur.contentView.trailingAnchor, constant: -20),
            pasteLinkButton.heightAnchor.constraint(greaterThanOrEqualToConstant: 50),
            pasteLinkButton.bottomAnchor.constraint(equalTo: view.safeAreaLayoutGuide.bottomAnchor, constant: -20)
        ])
    }
}

/// Draws four rounded corner brackets forming the QR framing guide.
final class QrReticleView: UIView {
    var strokeColor: UIColor = UIColor(red: 0x10 / 255.0, green: 0xB9 / 255.0, blue: 0x81 / 255.0, alpha: 1) {
        didSet { shapeLayer.strokeColor = strokeColor.cgColor }
    }

    private let shapeLayer = CAShapeLayer()
    private static let pulseAnimationKey = "qrReticlePulse"

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = .clear
        isUserInteractionEnabled = false
        shapeLayer.fillColor = UIColor.clear.cgColor
        shapeLayer.strokeColor = strokeColor.cgColor
        shapeLayer.lineWidth = 3
        shapeLayer.lineCap = .round
        shapeLayer.lineJoin = .round
        layer.addSublayer(shapeLayer)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    override func layoutSubviews() {
        super.layoutSubviews()
        shapeLayer.frame = bounds
        shapeLayer.path = Self.cornerPath(in: bounds, armLength: 36, cornerRadius: 16).cgPath
    }

    func startPulseAnimationIfAllowed() {
        guard !UIAccessibility.isReduceMotionEnabled else { return }
        guard layer.animation(forKey: Self.pulseAnimationKey) == nil else { return }

        let scale = CABasicAnimation(keyPath: "transform.scale")
        scale.fromValue = 1.0
        scale.toValue = 1.015

        let opacity = CABasicAnimation(keyPath: "opacity")
        opacity.fromValue = 0.85
        opacity.toValue = 1.0

        let group = CAAnimationGroup()
        group.animations = [scale, opacity]
        group.duration = 1.3
        group.autoreverses = true
        group.repeatCount = .infinity
        group.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
        layer.add(group, forKey: Self.pulseAnimationKey)
    }

    func stopPulseAnimation() {
        layer.removeAnimation(forKey: Self.pulseAnimationKey)
    }

    private static func cornerPath(in rect: CGRect, armLength: CGFloat, cornerRadius: CGFloat) -> UIBezierPath {
        let inset: CGFloat = 1.5
        let r = rect.insetBy(dx: inset, dy: inset)
        let arm = min(armLength, min(r.width, r.height) / 3)
        let rad = min(cornerRadius, arm)
        let path = UIBezierPath()

        // Top-left
        path.move(to: CGPoint(x: r.minX, y: r.minY + arm))
        path.addLine(to: CGPoint(x: r.minX, y: r.minY + rad))
        path.addArc(
            withCenter: CGPoint(x: r.minX + rad, y: r.minY + rad),
            radius: rad,
            startAngle: .pi,
            endAngle: 1.5 * .pi,
            clockwise: true
        )
        path.addLine(to: CGPoint(x: r.minX + arm, y: r.minY))

        // Top-right
        path.move(to: CGPoint(x: r.maxX - arm, y: r.minY))
        path.addLine(to: CGPoint(x: r.maxX - rad, y: r.minY))
        path.addArc(
            withCenter: CGPoint(x: r.maxX - rad, y: r.minY + rad),
            radius: rad,
            startAngle: 1.5 * .pi,
            endAngle: 0,
            clockwise: true
        )
        path.addLine(to: CGPoint(x: r.maxX, y: r.minY + arm))

        // Bottom-right
        path.move(to: CGPoint(x: r.maxX, y: r.maxY - arm))
        path.addLine(to: CGPoint(x: r.maxX, y: r.maxY - rad))
        path.addArc(
            withCenter: CGPoint(x: r.maxX - rad, y: r.maxY - rad),
            radius: rad,
            startAngle: 0,
            endAngle: 0.5 * .pi,
            clockwise: true
        )
        path.addLine(to: CGPoint(x: r.maxX - arm, y: r.maxY))

        // Bottom-left
        path.move(to: CGPoint(x: r.minX + arm, y: r.maxY))
        path.addLine(to: CGPoint(x: r.minX + rad, y: r.maxY))
        path.addArc(
            withCenter: CGPoint(x: r.minX + rad, y: r.maxY - rad),
            radius: rad,
            startAngle: 0.5 * .pi,
            endAngle: .pi,
            clockwise: true
        )
        path.addLine(to: CGPoint(x: r.minX, y: r.maxY - arm))

        return path
    }
}
