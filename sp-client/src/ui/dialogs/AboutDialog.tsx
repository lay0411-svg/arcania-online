import { DraggableDialog } from "./DraggableDialog";
import { RpgButton } from "../components/RpgButton";
import { VERSION_NUMBER } from "../../Config";

/** localStorage key for "About dialog dismissed" - versioned so users see the dialog again on upgrade */
export const ABOUT_DISMISSED_STORAGE_KEY = `aboutDismissed_v${VERSION_NUMBER}`;

interface AboutDialogProps {
    position: { x: number; y: number };
    onClose: () => void;
    zIndex?: number;
    onBringToFront?: () => void;
}

export function AboutDialog({
    position,
    onClose,
    zIndex,
    onBringToFront,
}: AboutDialogProps) {
    return (
        <DraggableDialog
            title="정보"
            position={position}
            id="about-dialog"
            zIndex={zIndex}
            onBringToFront={onBringToFront}
            onContextMenu={(e) => {
                e.preventDefault();
                onClose();
            }}
        >
            <div
                style={{
                    display: "flex",
                    flexDirection: "column",
                    flex: 1,
                    minHeight: 0,
                    overflow: "hidden",
                }}
            >
                <div
                    className="about-dialog-scroll"
                    style={{
                        color: "var(--rpg-parchment)",
                        fontFamily: "Georgia, serif",
                        fontSize: "16px",
                        lineHeight: "1.6",
                        marginBottom: "16px",
                        overflowY: "auto",
                        flex: 1,
                        minHeight: 0,
                    }}
                >
                <p style={{ margin: "0" }}>
                    헬브레스(Helbreath)의 완전한 게임 클라이언트는 아닙니다.
                </p>
                <p style={{ margin: "0" }}>
                    실제 에셋과 기본 메커니즘을 갖춘 기본 게임 클라이언트로, 여기서부터 확장해 나가는 것을 목적으로 합니다.
                </p>

                <h3 style={{ margin: "20px 0 8px 0", fontSize: "18px" }}>
                    변경 내역
                </h3><p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.9</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>남은 기타 아이템 추가</li>
                    <li>FXAA 후처리 셰이더 추가</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.8</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>발소리 추가</li>
                    <li>날씨 효과 추가</li>
                    <li>돌진 공격과 잔상 효과 지원</li>
                    <li>캐릭터 외형 설정 옵션 추가</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.7</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>아이템 버리기 지원</li>
                    <li>남은 장비 아이템 추가 (기타 아이템은 추후 추가)</li>
                    <li>특수 무기 효과 추가: 폭풍의 검, 별빛, 섬광, 광채, 색조 효과 — 일부는 아이템 생성 시에도 적용할 수 있습니다</li>
                    <li>캐릭터와 몬스터의 투명·냉기·광폭화 효과 도입</li>
                    <li>정식 프로셀라(Procella) 맵과 비공식 HB Sleepy Hollow 6 맵 추가</li>
                    <li>활 공격 지원</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.6</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>인벤토리 시스템과 약간의 아이템 추가</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.5</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>미리 생성된 미니맵 구현</li>
                    <li>평화/전투 모드, 걷기/달리기 모드, 아이템 줍기, 인사 동작 구현</li>
                    <li>NPC 소환 지원</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.4</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>공격 마법 추가 (피해 효과 없이)</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.3</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>이펙트 추가</li>
                </ul>
                <p style={{ margin: "0 0 4px 0", fontWeight: "bold" }}>v 0.2</p>
                <ul style={{ margin: "0 0 12px 0", paddingLeft: "20px" }}>
                    <li>기본 AI를 가진 몬스터 추가</li>
                    <li>기본 근접 전투 시스템 추가</li>
                </ul>
                </div>

                <div style={{ display: "flex", justifyContent: "center", flexShrink: 0, paddingTop: "12px" }}>
                <RpgButton onClick={onClose} style={{ width: "120px" }}>
                    확인
                </RpgButton>
                </div>
            </div>
        </DraggableDialog>
    );
}

