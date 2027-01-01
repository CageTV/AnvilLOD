#include "Controller.h"
#include "Settings.h"

namespace AnvilLOD
{
	namespace
	{
		constexpr float kCellSize = 4096.0f;

		/// Placed-reference rotation R = Rx(-x) * Ry(-y) * Rz(-z) (column vectors), the convention AnvilLOD's
		/// static LOD uses and that was verified against LODGen/DynDOLOD output. NiMatrix3 is entry[row][col].
		RE::NiMatrix3 ReferenceRotation(float a_x, float a_y, float a_z)
		{
			const float cx = std::cos(-a_x), sx = std::sin(-a_x);
			const float cy = std::cos(-a_y), sy = std::sin(-a_y);
			const float cz = std::cos(-a_z), sz = std::sin(-a_z);

			const float rx[3][3] = { { 1, 0, 0 }, { 0, cx, -sx }, { 0, sx, cx } };
			const float ry[3][3] = { { cy, 0, sy }, { 0, 1, 0 }, { -sy, 0, cy } };
			const float rz[3][3] = { { cz, -sz, 0 }, { sz, cz, 0 }, { 0, 0, 1 } };

			float xy[3][3]{};
			for (int i = 0; i < 3; ++i)
				for (int j = 0; j < 3; ++j)
					for (int k = 0; k < 3; ++k) xy[i][j] += rx[i][k] * ry[k][j];

			RE::NiMatrix3 m;
			for (int i = 0; i < 3; ++i)
				for (int j = 0; j < 3; ++j) {
					float v = 0;
					for (int k = 0; k < 3; ++k) v += xy[i][k] * rz[k][j];
					m.entry[i][j] = v;
				}
			return m;
		}

		std::int32_t CellOf(float a_coord) { return static_cast<std::int32_t>(std::floor(a_coord / kCellSize)); }

		/// The game's own NiObject::Clone (a NiCloningProcess, what the engine uses when a reference loads its 3D).
		/// CreateDeepCopy streams the model through a memory stream instead and crashes on Havok collision
		/// (bhkRigidBody) in full models such as campfires. Declared here because only the 1.7 CommonLib exposes it.
		RE::NiObject* CloneModel(RE::NiObject* a_object)
		{
			using func_t = RE::NiObject* (*)(RE::NiObject*);
			static REL::Relocation<func_t> func{ RELOCATION_ID(68835, 70187) };
			return func(a_object);
		}

		/// Distant copies need no physics: drop collision from the clone (never from the shared template).
		void StripCollision(RE::NiAVObject* a_object, int a_depth = 0)
		{
			if (!a_object || a_depth > 64) {
				return;
			}
			a_object->collisionObject.reset();
			if (auto* node = a_object->AsNode()) {
				for (auto& child : node->GetChildren()) {
					StripCollision(child.get(), a_depth + 1);
				}
			}
		}

		/// Birds, fish and other critter models (BIRDS.esl's seagulls and hawks are DynDOLOD "Far LOD" grid objects): they only make sense
		/// moving, and a still copy hangs in the air at its spawn point, so they are only drawn while the animation is on.
		bool IsCritterMesh(std::string a_path)
		{
			std::ranges::transform(a_path, a_path.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
			return a_path.starts_with("critters\\") || a_path.find("\\critters\\") != std::string::npos;
		}

		/// Water-shader planes (lakes, pools, streams), as opposed to waterfall / creek effect meshes.
		bool IsWaterMesh(std::string a_path)
		{
			std::ranges::transform(a_path, a_path.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
			return a_path.find("water") != std::string::npos && a_path.find("waterfall") == std::string::npos &&
			       a_path.find("waterwheel") == std::string::npos;
		}

		void CollectControllers(RE::NiObjectNET* a_object, std::vector<RE::NiTimeController*>& a_out)
		{
			if (!a_object) {
				return;
			}
			int guard = 0;
			for (auto* c = a_object->GetControllers(); c && guard < 64; c = c->next.get(), ++guard) {
				if (!c->target) {
					c->SetTarget(a_object);
				}
				a_out.push_back(c);
			}
		}

		/// Every controller in a model: on nodes and geometry (transform / visibility / morph) and on shader
		/// properties (UV scrolling and alpha of waterfalls, creeks, fire). NiControllerManagers go first so their
		/// sequences have driven the interpolators before the controllers that apply them are updated.
		void CollectTree(RE::NiAVObject* a_object, std::vector<RE::NiTimeController*>& a_out, int a_depth = 0)
		{
			if (!a_object || a_depth > 64) {
				return;
			}
			CollectControllers(a_object, a_out);
			if (auto* geom = a_object->AsGeometry()) {
#if ANVILLOD_RUNTIME_LINE == 17 || ANVILLOD_RUNTIME_LINE == 14
				CollectControllers(geom->GetGeometryRuntimeData().shaderProperty.get(), a_out);
#else
				CollectControllers(geom->GetGeometryRuntimeData().properties[RE::BSGeometry::States::kEffect].get(), a_out);
#endif
			}
			if (auto* node = a_object->AsNode()) {
				for (auto& child : node->GetChildren()) {
					CollectTree(child.get(), a_out, a_depth + 1);
				}
			}
		}

		/// NiQuatTransform's memory layout (CommonLib only forward-declares the type): rotation w,x,y,z, translation, scale. An
		/// interpolator that has nothing to say about a channel leaves it at -FLT_MAX.
		struct QuatTransform
		{
			float w{ -FLT_MAX }, x{ -FLT_MAX }, y{ -FLT_MAX }, z{ -FLT_MAX };
			float tx{ -FLT_MAX }, ty{ -FLT_MAX }, tz{ -FLT_MAX };
			float scale{ -FLT_MAX };
		};
		static_assert(sizeof(QuatTransform) == 32);

		bool Valid(float a_value)
		{
			return a_value > -1.0e30f;
		}

		/// Quaternion to rotation matrix (the older CommonLib line has no NiQuaternion::ToRotation).
		RE::NiMatrix3 ToMatrix(float w, float x, float y, float z)
		{
			RE::NiMatrix3 m;
			m.entry[0][0] = 1.0f - 2.0f * (y * y + z * z);
			m.entry[0][1] = 2.0f * (x * y - w * z);
			m.entry[0][2] = 2.0f * (x * z + w * y);
			m.entry[1][0] = 2.0f * (x * y + w * z);
			m.entry[1][1] = 1.0f - 2.0f * (x * x + z * z);
			m.entry[1][2] = 2.0f * (y * z - w * x);
			m.entry[2][0] = 2.0f * (x * z - w * y);
			m.entry[2][1] = 2.0f * (y * z + w * x);
			m.entry[2][2] = 1.0f - 2.0f * (x * x + y * y);
			return m;
		}

		/// A clone's controllers are never advanced by the engine (their times stay at -FLT_MAX), so a windmill drawn as LOD stood
		/// still. Play the sequences ourselves: evaluate each transform interpolator of an animating sequence at the sequence's own
		/// time and write the result into the node it drives. Only transform channels (blades, water wheels, flags).
		void DriveSequences(const std::vector<RE::NiTimeController*>& a_controllers, RE::NiAVObject* a_root, float a_now)
		{
			for (auto* ctl : a_controllers) {
				auto* mgr = netimmerse_cast<RE::NiControllerManager*>(ctl);
				if (!mgr) {
					continue;
				}
				for (auto& seq : mgr->sequenceArray) {
					if (!seq || !seq->Animating()) {
						continue;
					}
					const float begin = seq->beginKeyTime, span = seq->endKeyTime - seq->beginKeyTime;
					const float x = a_now * (seq->frequency > 0.0f ? seq->frequency : 1.0f);
					float       t = begin;
					if (span > 0.0001f) {
						switch (seq->cycleType.get()) {
						case RE::NiTimeController::CycleType::kClamp:
							t = begin + std::min(x, span);
							break;
						case RE::NiTimeController::CycleType::kReverse:
							{
								const float m = std::fmod(x, span * 2.0f);
								t = begin + (m > span ? span * 2.0f - m : m);
							}
							break;
						default:
							t = begin + std::fmod(x, span);
							break;
						}
					}
					const auto count = std::min(seq->interpArray.size(), seq->idTagArray.size());
					for (std::size_t i = 0; i < count; ++i) {
						auto* interp = seq->interpArray[i].interpolator.get();
						if (!interp || !interp->IsTransformValueSupported()) {
							continue;
						}
						auto* target = a_root->GetObjectByName(seq->idTagArray[i].avObjectName);
						if (!target) {
							continue;
						}
						QuatTransform value;
						if (!interp->Update1(t, target, reinterpret_cast<RE::NiQuatTransform&>(value))) {
							continue;
						}
						if (Valid(value.w)) {
							target->local.rotate = ToMatrix(value.w, value.x, value.y, value.z);
						}
						if (Valid(value.tx)) {
							target->local.translate = RE::NiPoint3(value.tx, value.ty, value.tz);
						}
						if (Valid(value.scale)) {
							target->local.scale = value.scale;
						}
					}
				}
			}
		}

		/// Models that animate through a controller manager (windmill blades, water wheels) only move while a
		/// sequence plays; the game starts one when the reference loads, so do the same for our copy.
		void StartSequences(const std::vector<RE::NiTimeController*>& a_controllers)
		{
			for (auto* c : a_controllers) {
				auto* manager = netimmerse_cast<RE::NiControllerManager*>(c);
				if (!manager) {
					continue;
				}
				bool playing = false;
				for (auto& seq : manager->sequenceArray) {
					playing = playing || (seq && seq->Animating());
				}
				if (playing) {
					continue;
				}
				for (auto& seq : manager->sequenceArray) {
					if (seq) {
						seq->Activate(0, false, 1.0f, 0.0f, nullptr, false);
						break;
					}
				}
			}
		}
	}

	Controller& Controller::Get()
	{
		static Controller instance;
		return instance;
	}

	/// A walled city's child worldspace (Whiterun) is flagged NoGrass and uses the parent's land: inside the cells the game keeps loaded around
	/// the player there is real terrain with its grass switched off, and the baked-grass LOD terrain is hidden, so the ground reads as bare
	/// dirt in a square that follows the player (Whiterun, 2026-10-14). Clearing the flag in memory lets the game draw grass there like in the
	/// open country: no plugin, nothing written to disk.
	void Controller::ClearCityNoGrass()
	{
		if (!Settings::Get().cityGrass) {
			return;
		}
		auto* data = RE::TESDataHandler::GetSingleton();
		if (!data) {
			return;
		}
		int cleared = 0;
		for (auto* ws : data->GetFormArray<RE::TESWorldSpace>()) {
			if (!ws || !ws->parentWorld || !ws->parentUseFlags.any(RE::TESWorldSpace::ParentUseFlag::kUseLandData)) {
				continue;
			}
			if (ws->flags.any(RE::TESWorldSpace::Flag::kNoGrass)) {
				ws->flags.reset(RE::TESWorldSpace::Flag::kNoGrass);
				++cleared;
				logger::info("Real grass switched on in {} (a child worldspace that uses its parent's land)", ws->GetFormEditorID() ? ws->GetFormEditorID() : "?");
			}
		}
		if (cleared == 0) {
			logger::info("Real grass in walled cities: no child worldspace had the NoGrass flag");
		}
	}

	void Controller::OnDataLoaded()
	{
		ClearCityNoGrass();
		LoadDynamic();
		LoadUndersides();  // after the dynamic file: they share the mesh string table
		LoadCopies();
		LoadNative();
	}

	/// AnvilLOD.native, written when the generator turned waterfalls, windmill fans and water wheels into real references in AnvilLOD.esp
	/// (the engine animates real references; a model attached by a plugin it never updates). Their enable state follows the vanilla
	/// reference they stand for: the job DynDOLOD's script or DLL does for its own references.
	void Controller::LoadNative()
	{
		NativeFile file;
		if (!file.Read("Data/SKSE/Plugins/AnvilLOD/AnvilLOD.native")) {
			return;
		}
		auto* data = RE::TESDataHandler::GetSingleton();
		if (!data) {
			return;
		}
		std::size_t missing = 0;
		for (const auto& e : file.entries) {
			NativeItem item;
			item.source = data->LookupFormID(e.sourceLocalId, file.strings[e.sourcePlugin]);
			item.native = data->LookupFormID(e.nativeLocalId, file.strings[e.nativePlugin]);
			if (item.native == 0 || item.source == 0) {
				++missing;  // AnvilLOD.esp is not enabled, or a plugin is gone
				continue;
			}
			if (e.parentPlugin != NativeEntry::kNone) {
				item.parent = data->LookupFormID(e.parentLocalId, file.strings[e.parentPlugin]);
			}
			item.opposite = (e.flags & NativeEntry::kOpposite) != 0;
			item.initiallyDisabled = (e.flags & NativeEntry::kInitiallyDisabled) != 0;
			item.nearOnly = (e.flags & NativeEntry::kNear) != 0;
			// The fires, candles and streams of AnvilLOD Effects.esp: hundreds of particle systems enabled all over the map (the far grid) crashed
			// the renderer when the player turned toward them (Riften, 2026-10-13), so these are only ever enabled close to the player.
			item.effects = file.strings[e.nativePlugin].rfind("AnvilLOD Effects", 0) == 0;
			item.x = e.x;
			item.y = e.y;
			_nearNatives += item.nearOnly ? 1 : 0;
			_natives.push_back(item);
		}
		logger::info("Native grid objects: {} real references in AnvilLOD.esp follow the enable state of their vanilla references ({} of them only within the near grid distance), {} skipped (plugin not in the load order)", _natives.size(), _nearNatives, missing);
	}

	/// AnvilLOD.copies, written by the generator when "Parent > Child copies" is on: the references around Whiterun, Solitude, Windhelm and
	/// Riften that those walled cities' child worldspaces leave out, so the view over the wall is empty. DynDOLOD puts copies of them into
	/// the child worldspace with a plugin; here the model is attached at the reference's place while the player is in that worldspace
	/// and the object is inside the loaded cells (outside them the parent's LOD is drawn).
	void Controller::LoadCopies()
	{
		CopyFile file;
		if (!file.Read("Data/SKSE/Plugins/AnvilLOD/AnvilLOD.copies")) {
			return;
		}
		auto* data = RE::TESDataHandler::GetSingleton();
		if (!data) {
			return;
		}

		std::unordered_map<std::uint32_t, std::uint32_t> meshOf;  // the file's string index -> our shared mesh table
		std::size_t                                      missingWorld = 0;
		for (const auto& e : file.entries) {
			Item item;
			item.world = data->LookupFormID(e.worldLocalId, file.strings[e.worldPlugin]);
			if (item.world == 0) {
				++missingWorld;  // the plugin is not in this load order any more
				continue;
			}
			auto it = meshOf.find(e.model);
			if (it == meshOf.end()) {
				_meshes.push_back(file.strings[e.model]);
				it = meshOf.emplace(e.model, static_cast<std::uint32_t>(_meshes.size() - 1)).first;
			}
			item.mesh = it->second;
			item.pos = RE::NiPoint3(e.pos[0], e.pos[1], e.pos[2]);
			item.rot = ReferenceRotation(e.rot[0], e.rot[1], e.rot[2]);
			item.scale = e.scale;
			item.cellX = CellOf(e.pos[0]);
			item.cellY = CellOf(e.pos[1]);
			item.copy = true;
			item.childCell = (e.flags & CopyEntry::kChildCell) != 0;
			_byWorld[item.world].push_back(_items.size());
			_items.push_back(std::move(item));
			++_copyCount;
		}
		logger::info("Parent > Child copies: {} references around walled cities, {} skipped: plugin not loaded", _copyCount, missingWorld);
	}

	/// AnvilLOD.underside, written by the generator: child worldspaces (Markarth, Sovngarde, Deepwood Redoubt, ...) share cell
	/// coordinates with their parent, so an always-enabled underside reference there is drawn in the parent as a slab.
	/// DynDOLOD enables such references from a script; here the underside is simply drawn while the player is in that worldspace.
	/// One line per worldspace: plugin|local FormID (hex)|model relative to Data\meshes|EditorID.
	void Controller::LoadUndersides()
	{
		std::ifstream in("Data/SKSE/Plugins/AnvilLOD/AnvilLOD.underside");
		auto*         data = RE::TESDataHandler::GetSingleton();
		if (!in || !data) {
			return;
		}

		std::size_t found = 0, missing = 0;
		std::string line;
		while (std::getline(in, line)) {
			if (!line.empty() && line.back() == '\r') {
				line.pop_back();
			}
			if (line.empty() || line[0] == '#') {
				continue;
			}
			std::vector<std::string> parts;
			for (std::size_t start = 0;;) {
				const auto bar = line.find('|', start);
				parts.push_back(line.substr(start, bar == std::string::npos ? bar : bar - start));
				if (bar == std::string::npos) {
					break;
				}
				start = bar + 1;
			}
			if (parts.size() < 3) {
				logger::warn("AnvilLOD.underside: bad line: {}", line);
				continue;
			}
			std::uint32_t localId = 0;
			try {
				localId = static_cast<std::uint32_t>(std::stoul(parts[1], nullptr, 16));
			} catch (const std::exception&) {
				logger::warn("AnvilLOD.underside: bad FormID in line: {}", line);
				continue;
			}
			Item item;
			item.world = data->LookupFormID(localId, parts[0]);
			if (item.world == 0) {
				++missing;  // plugin not in this load order any more
				continue;
			}
			_meshes.push_back(parts[2]);
			item.mesh = static_cast<std::uint32_t>(_meshes.size() - 1);
			item.pos = RE::NiPoint3(0.0f, 0.0f, -500.0f);  // where DynDOLOD and AnvilLOD.esp place it
			item.rot = ReferenceRotation(0.0f, 0.0f, 0.0f);
			item.underside = true;
			_byWorld[item.world].push_back(_items.size());
			_items.push_back(std::move(item));
			++found;
		}
		logger::info("Underside: {} child worldspaces drawn by the plugin, {} skipped: plugin not loaded", found, missing);
	}

	void Controller::LoadDynamic()
	{
		DataFile file;
		if (!file.Read("Data/SKSE/Plugins/AnvilLOD/AnvilLOD.dyn")) {
			return;
		}

		auto* data = RE::TESDataHandler::GetSingleton();
		if (!data) {
			return;
		}

		_meshes = std::move(file.strings);
		std::size_t missingPlugin = 0;
		for (const auto& e : file.entries) {
			Item item;
			item.ref = data->LookupFormID(e.refLocalId, _meshes[e.refPlugin]);
			item.world = data->LookupFormID(e.worldLocalId, _meshes[e.worldPlugin]);
			if (item.ref == 0 || item.world == 0) {
				++missingPlugin;  // plugin not in this load order any more
				continue;
			}
			if (e.parentPlugin != DynamicEntry::kNone) {
				item.parent = data->LookupFormID(e.parentLocalId, _meshes[e.parentPlugin]);
			}
			item.mesh = e.mesh;
			item.pos = RE::NiPoint3(e.pos[0], e.pos[1], e.pos[2]);
			item.rot = ReferenceRotation(e.rot[0], e.rot[1], e.rot[2]);
			item.scale = e.scale;
			item.cellX = CellOf(e.pos[0]);
			item.cellY = CellOf(e.pos[1]);
			item.opposite = (e.flags & DynamicEntry::kOpposite) != 0;
			item.initiallyDisabled = (e.flags & DynamicEntry::kInitiallyDisabled) != 0;
			item.grid = (e.flags & DynamicEntry::kGridObject) != 0;
			item.nearGrid = (e.flags & DynamicEntry::kNearGrid) != 0;
			item.neverFade = (e.flags & DynamicEntry::kNeverFade) != 0;
			item.glow = (e.flags & DynamicEntry::kGlow) != 0;
			item.standIn = (e.flags & DynamicEntry::kStandIn) != 0;
			item.nativeBacked = (e.flags & DynamicEntry::kNativeBacked) != 0;
			_glowCount += item.glow ? 1 : 0;
			item.water = item.grid && IsWaterMesh(_meshes[e.mesh]);
			item.critter = item.grid && IsCritterMesh(_meshes[e.mesh]);
			_gridCount += item.grid ? 1 : 0;
			_byWorld[item.world].push_back(_items.size());
			_items.push_back(std::move(item));
		}

		logger::info("Dynamic LOD: {} references in {} worldspaces, {} of them grid objects (water, waterfalls, fires, windmills); {} skipped: plugin not loaded",
			_items.size(), _byWorld.size(), _gridCount, missingPlugin);
	}

	void Controller::Start()
	{
		if (_items.empty() || _running.exchange(true)) {
			return;
		}
		std::thread([this] {
			for (;;) {
				std::this_thread::sleep_for(std::chrono::milliseconds(Settings::Get().updateIntervalMs));
				if (_queued.exchange(true)) {
					continue;  // previous update still waiting for the main thread
				}
				SKSE::GetTaskInterface()->AddTask([this] {
					Update();
					_queued = false;
				});
			}
		}).detach();

		// Animation ticks for drawn grid objects, on the main thread like everything that touches the scene graph.
		if (_gridCount > 0) {
			std::thread([this] {
				for (;;) {
					const auto& s = Settings::Get();
					const auto  fps = s.animate ? s.animationFps : 0u;
					std::this_thread::sleep_for(std::chrono::milliseconds(fps == 0 ? 500 : std::max<std::uint32_t>(8, 1000 / fps)));
					if (fps == 0 || _animatedShown == 0) {
						continue;
					}
					if (_animQueued.exchange(true)) {
						if (Settings::Get().verboseLog && ++_animSkipped % 500 == 1) {
							logger::info("Animate: previous tick still queued ({} skipped so far)", _animSkipped);
						}
						continue;
					}
					SKSE::GetTaskInterface()->AddTask([this] {
						Animate();
						_animQueued = false;
					});
				}
			}).detach();
		}

		// The water around the walled cities (copies): their texture scrolls, ~15 times a second, on the main thread.
		if (_copyCount > 0) {
			std::thread([this] {
				for (;;) {
					std::this_thread::sleep_for(std::chrono::milliseconds(66));
					if (_waterShown == 0 || (!Settings::Get().animateWater && !_waterOpacityDirty)) {
						continue;
					}
					if (_waterQueued.exchange(true)) {
						continue;
					}
					SKSE::GetTaskInterface()->AddTask([this] {
						ScrollWater();
						_waterQueued = false;
					});
				}
			}).detach();
		}
	}

	void Controller::Reset()
	{
		_waterShown = 0;
		for (auto i : _shown) {
			_items[i].scrollProps.clear();
			_items[i].controllers.clear();
			_items[i].node.reset();
		}
		_shown.clear();
		_animatedShown = 0;
		if (_root && _root->parent) {
			_root->parent->DetachChild(_root.get());
		}
		_root.reset();
	}

	namespace
	{
		void EnableRef(RE::TESObjectREFR* a_ref)
		{
#if ANVILLOD_RUNTIME_LINE == 17 || ANVILLOD_RUNTIME_LINE == 14
			a_ref->Enable(false);
#else
			using func_t = void (*)(RE::TESObjectREFR*, bool);
			static REL::Relocation<func_t> func{ RELOCATION_ID(19373, 19800) };
			func(a_ref, false);
#endif
		}
	}

	/// Keeps each native grid object's enable state equal to its vanilla reference's: the reference itself when it is in memory, else
	/// its enable parent, else its initial state (the same rules as IsEnabled for the objects the plugin draws itself).
	void Controller::UpdateNative()
	{
		std::size_t enabled = 0;
		// Near grid objects (fires, candles, streams) are only worth their particles and lights close to the player: within the near grid
		// distance, with 10% of slack for those already on so the edge does not flicker. Only in an exterior; indoors they are off.
		const auto* player = RE::PlayerCharacter::GetSingleton();
		const bool  outside = player && player->GetWorldspace() != nullptr;
		const float px = outside ? player->GetPositionX() : 0.0f;
		const float py = outside ? player->GetPositionY() : 0.0f;
		const float nearOn = Settings::Get().nearGridDistance;
		const float nearOff = nearOn * 1.1f;
		const float kEffectsDistance = Settings::Get().effectsDistance;  // about five cells by default: the loaded area plus a little
		for (const auto& n : _natives) {
			bool wanted;
			if (const auto* src = RE::TESForm::LookupByID<RE::TESObjectREFR>(n.source)) {
				// The vanilla reference's own 3D is up when its cell is loaded: then it is the one to see, not our copy of it.
				wanted = !src->IsDisabled() && !src->IsDeleted() && !src->Is3DLoaded();
			} else if (n.parent != 0) {
				const auto* parent = RE::TESForm::LookupByID<RE::TESObjectREFR>(n.parent);
				wanted = parent ? parent->IsDisabled() == n.opposite : !n.initiallyDisabled;
			} else {
				wanted = !n.initiallyDisabled;
			}
			auto* ref = RE::TESForm::LookupByID<RE::TESObjectREFR>(n.native);
			if (!ref || ref->IsDeleted()) {
				continue;
			}
			if (wanted && (n.nearOnly || n.effects)) {
				const float dx = n.x - px;
				const float dy = n.y - py;
				const float on = n.effects ? std::min(nearOn, kEffectsDistance) : nearOn;
				const float limit = ref->IsDisabled() ? on : on * 1.1f;
				wanted = outside && dx * dx + dy * dy <= limit * limit;
			}
			if (wanted == ref->IsDisabled()) {
				if (Settings::Get().verboseLog) {
					logger::info("native {} {:08X} at {:.0f},{:.0f}", wanted ? "ON " : "off", n.native, n.x, n.y);
				}
				if (wanted) {
					EnableRef(ref);
				} else {
					ref->Disable();
				}
			}
			enabled += wanted ? 1 : 0;
		}
		_nativeEnabled = enabled;
	}

	RE::NiNode* Controller::Root()
	{
		auto* tes = RE::TES::GetSingleton();
		if (!tes || !tes->objRoot) {
			return nullptr;
		}
		if (!_root) {
			_root = RE::NiPointer<RE::NiNode>(RE::NiNode::Create());
			_root->name = "AnvilLOD Dynamic LOD";
		}
		if (_root->parent != tes->objRoot) {
			if (_root->parent) {
				_root->parent->DetachChild(_root.get());
			}
			tes->objRoot->AttachChild(_root.get(), true);
		}
		return _root.get();
	}

	std::int32_t Controller::LoadedGridHalf()
	{
		std::int32_t grids = 5;
		if (auto* ini = RE::INISettingCollection::GetSingleton()) {
			if (auto* s = ini->GetSetting("uGridsToLoad:General"); s) {
				grids = static_cast<std::int32_t>(s->data.u);  // data.u exists in both CommonLib lines (GetUInt was renamed in 7.x)
			}
		}
		return std::max(1, grids) / 2;
	}

	bool Controller::IsEnabled(const Item& a_item) const
	{
		// The reference itself, when it's in memory (persistent, or its cell is loaded).
		if (const auto* ref = RE::TESForm::LookupByID<RE::TESObjectREFR>(a_item.ref)) {
			return !ref->IsDisabled() && !ref->IsDeleted();
		}
		// Otherwise follow its enable parent (always persistent, so always in memory).
		if (a_item.parent != 0) {
			if (const auto* parent = RE::TESForm::LookupByID<RE::TESObjectREFR>(a_item.parent)) {
				return parent->IsDisabled() == a_item.opposite;
			}
		}
		return !a_item.initiallyDisabled;
	}

	bool Controller::WantShown(const Item& a_item, const RE::NiPoint3& a_player, std::int32_t a_pcx, std::int32_t a_pcy, std::int32_t a_half, RE::FormID a_playerWorld) const
	{
		const auto& settings = Settings::Get();
		if (a_item.underside) {
			return settings.undersides;  // no reference behind it and no distance: it's there while the player is in its worldspace
		}
		if (a_item.copy) {
			// A reference the child worldspace left out: where the engine has loaded the child's cell it hides the parent's LOD and
			// the object is simply missing, so draw it, but only inside the loaded cells (beyond them the parent's LOD shows it).
			if (!settings.parentCopies || (!settings.parentCopyAllCells && !a_item.childCell)) {
				return false;
			}
			if (a_item.childCell) {
				// The engine hides the parent's LOD in every cell the child worldspace has, loaded or not (measured at Whiterun: the
				// bare area reaches well past the loaded cells), so these are drawn wherever they are; iMaxShown keeps the nearest.
				return true;
			}
			const auto reach = a_half + settings.parentCopyExtraCells;
			return std::abs(a_item.cellX - a_pcx) <= reach && std::abs(a_item.cellY - a_pcy) <= reach;
		}
		if (a_item.nativeBacked && a_item.world == a_playerWorld) {
			return false;  // its real reference draws it here (AnvilLOD.esp); the model is only for other worldspaces, a walled city
		}
		if (a_item.grid ?(!settings.gridObjects || (a_item.water && !settings.waterPlanes)) : !settings.enabled) {
			return false;
		}
		if (a_item.critter && !settings.animate) {
			return false;  // a frozen bird hangs in the air; it is drawn only when it can move
		}
		if (a_item.glow && (!settings.glowWindows || _glowFactor <= 0.001f)) {
			return false;  // windows are dark by day: nothing to draw
		}
		// Inside the loaded cells the real object is (or would be) there. Not for an object of the parent worldspace seen from a child
		// one (Whiterun's windmills and water planes while the player is in the city's worldspace): the child has no such reference.
		// Except a stand-in the city has the real object for (ChildworldMatches): there the real one is in the loaded cells, and
		// beyond them the stand-in is all there is.
		if ((a_item.world == a_playerWorld || a_item.standIn) && std::abs(a_item.cellX - a_pcx) <= a_half && std::abs(a_item.cellY - a_pcy) <= a_half) {
			return false;
		}
		const float dx = a_item.pos.x - a_player.x, dy = a_item.pos.y - a_player.y;
		const float maxDist = !a_item.grid ? settings.maxDistance :
		                      a_item.neverFade ? std::numeric_limits<float>::max() / 4.0f :
		                      a_item.nearGrid  ? settings.nearGridDistance :
		                                         settings.farGridDistance;
		if (!a_item.neverFade && dx * dx + dy * dy > maxDist * maxDist) {
			return false;
		}
		if (const auto* ref = RE::TESForm::LookupByID<RE::TESObjectREFR>(a_item.ref); ref && ref->Is3DLoaded()) {
			return false;
		}
		return IsEnabled(a_item);
	}

	namespace
	{
		/// A skinned shape (a cloth banner or flag that moves with bones) drawn from a clone has no skeleton to take its bones from: its
		/// vertices end up wherever the garbage bone transforms put them, like exploding body armor (Whiterun's tower flags, 2026-10-13).
		bool HasSkinnedShape(RE::NiAVObject* a_object, int a_depth = 0)
		{
			if (!a_object || a_depth > 64) {
				return false;
			}
			if (auto* geom = a_object->AsGeometry()) {
				if (geom->GetGeometryRuntimeData().skinInstance) {
					return true;
				}
			}
			if (auto* node = a_object->AsNode()) {
				for (auto& child : node->GetChildren()) {
					if (HasSkinnedShape(child.get(), a_depth + 1)) {
						return true;
					}
				}
			}
			return false;
		}
	}

	RE::NiNode* Controller::Template(std::uint32_t a_mesh)
	{
		if (auto it = _templates.find(a_mesh); it != _templates.end()) {
			return it->second.get();
		}
		if (_failedMeshes.contains(a_mesh)) {
			return nullptr;
		}

		RE::BSModelDB::DBTraits::ArgsType args{};
		RE::NiPointer<RE::NiNode>         model;
		const auto&                       path = _meshes[a_mesh];
		auto                              rc = RE::BSModelDB::Demand(path.c_str(), model, args);
		if (rc != RE::BSResource::ErrorCode::kNone || !model) {
			const auto withPrefix = "meshes\\" + path;
			rc = RE::BSModelDB::Demand(withPrefix.c_str(), model, args);
		}
		if (rc != RE::BSResource::ErrorCode::kNone || !model) {
			logger::warn("Dynamic LOD: could not load {}", path);
			_failedMeshes.insert(a_mesh);
			return nullptr;
		}
		if (HasSkinnedShape(model.get())) {
			logger::info("Dynamic LOD: {} has skinned shapes (a cloth banner or flag); it can't be drawn from a clone, so it is left out", path);
			_failedMeshes.insert(a_mesh);
			return nullptr;
		}
		auto* raw = model.get();
		_templates.emplace(a_mesh, std::move(model));
		return raw;
	}

	namespace
	{
		/// The engine takes every child of the object root (from the third on) for a loaded cell. When it collects what to draw it leaves out
		/// a cell's children 0, 1 and 4, child 2 in worldspaces with fixed dimensions, and the first part of child 6. Our root is such a child,
		/// so a copy in one of those slots was never drawn (after loading in: the ones closest to the player). Slots 0 to 6 stay empty.
		void AttachCopy(RE::NiNode* a_root, RE::NiAVObject* a_copy)
		{
			constexpr std::uint16_t kFirstDrawnSlot = 7;
			const auto&             children = a_root->GetChildren();
			std::uint16_t           slot = kFirstDrawnSlot;
			while (slot < children.capacity() && children[slot]) {
				++slot;
			}
			a_root->SetAt(slot, a_copy);
		}
	}

	void Controller::Show(Item& a_item)
	{
		auto* root = Root();
		auto* tmpl = root ? Template(a_item.mesh) : nullptr;
		if (!tmpl) {
			return;
		}

		RE::NiPointer<RE::NiObject> copy(CloneModel(tmpl));
		auto* node = copy ? netimmerse_cast<RE::NiAVObject*>(copy.get()) : nullptr;
		if (!node) {
			return;
		}
		StripCollision(node);

		node->local.translate = a_item.pos;
		if (a_item.water) {
			node->local.translate.z -= 28.0f;  // a plane at the height of the real water flickers; just below it the real water covers it where both are drawn
		}
		node->local.rotate = a_item.rot;
		node->local.scale = a_item.scale;
		AttachCopy(root, node);
		node->SetAppCulled(false);

		const auto& settings = Settings::Get();
		const bool  animate = a_item.grid && settings.animate && settings.animationFps > 0;
		if (animate) {
			CollectTree(node, a_item.controllers);
			if (!a_item.controllers.empty()) {
				std::ranges::stable_partition(a_item.controllers, [](RE::NiTimeController* c) { return netimmerse_cast<RE::NiControllerManager*>(c) != nullptr; });
				RE::NiTimeController::StartAnimations(node);
				StartSequences(a_item.controllers);
				// A clone's controllers come out never started (start / last time at -FLT_MAX after 100 s of updates, 2026-10-11):
				// do what the loader does to a scene graph that has animations, then start the plain controllers explicitly.
				{
					bool selective = true, rigid = false;
					node->SetSelectiveUpdateFlags(selective, true, rigid);
					const float now = Seconds();
					for (auto* ctl : a_item.controllers) {
						if (!netimmerse_cast<RE::NiControllerManager*>(ctl)) {
							ctl->Start(now);
						}
					}
				}
				++_animatedShown;
				if (settings.verboseLog && _animLogged.size() < 40 && _animLogged.insert(a_item.mesh).second) {
					logger::info("anim {}: {} controllers", _meshes[a_item.mesh], a_item.controllers.size());
					for (auto* ctl : a_item.controllers) {
						const char* name = ctl->GetRTTI() ? ctl->GetRTTI()->GetName() : "?";
						if (auto* mgr = netimmerse_cast<RE::NiControllerManager*>(ctl)) {
							logger::info("  {} sequences={}", name, mgr->sequenceArray.size());
							for (auto& seq : mgr->sequenceArray) {
								if (seq) {
									logger::info("    seq '{}' animating={} state={}", seq->name.c_str(), seq->Animating(), static_cast<int>(seq->state.get()));
								}
							}
						} else {
							logger::info("  {} flags={:#x} freq={} phase={} start={} last={}", name, static_cast<unsigned>(ctl->flags.underlying()), ctl->frequency, ctl->phase, ctl->startTime, ctl->lastTime);
						}
					}
				}
			}
		}

		a_item.node = RE::NiPointer<RE::NiAVObject>(node);
		if (a_item.glow) {
			PrepareGlow(a_item);
		}
		if (a_item.copy && Settings::Get().animateWater) {
			PrepareScroll(a_item);
		}

		RE::NiUpdateData update{ animate ? Seconds() : 0.0f, RE::NiUpdateData::Flag::kNone };
		node->Update(update);
		ForceFadeIn(a_item);  // after the update: it may recompute the fade
	}

	namespace
	{
		RE::BSLightingShaderProperty* LightingProperty(RE::BSGeometry* a_geom)
		{
#if ANVILLOD_RUNTIME_LINE == 17 || ANVILLOD_RUNTIME_LINE == 14
			auto* prop = a_geom->GetGeometryRuntimeData().shaderProperty.get();
#else
			auto* prop = a_geom->GetGeometryRuntimeData().properties[RE::BSGeometry::States::kEffect].get();
#endif
			return prop ? netimmerse_cast<RE::BSLightingShaderProperty*>(prop) : nullptr;
		}

		void CollectLightingProperties(RE::NiAVObject* a_object, std::vector<RE::BSLightingShaderProperty*>& a_out, int a_depth = 0)
		{
			if (!a_object || a_depth > 64) {
				return;
			}
			if (auto* geom = a_object->AsGeometry()) {
				if (auto* prop = LightingProperty(geom)) {
					a_out.push_back(prop);
				}
			}
			if (auto* node = a_object->AsNode()) {
				for (auto& child : node->GetChildren()) {
					CollectLightingProperties(child.get(), a_out, a_depth + 1);
				}
			}
		}

		/// 0 by day, 1 at night: fades in from dusk start to dusk end, stays on past midnight, fades out from dawn start to dawn end.
		float GlowAmount(float a_hour, const Settings& a_s)
		{
			const auto ramp = [](float x, float a, float b) { return b <= a ? (x >= b ? 1.0f : 0.0f) : std::clamp((x - a) / (b - a), 0.0f, 1.0f); };
			if (a_hour >= a_s.glowDuskStart) {
				return ramp(a_hour, a_s.glowDuskStart, a_s.glowDuskEnd);
			}
			if (a_hour <= a_s.glowDawnEnd) {
				return 1.0f - ramp(a_hour, a_s.glowDawnStart, a_s.glowDawnEnd);
			}
			return 0.0f;
		}
	}

	/// The glow meshes carry the External_Emittance shader flag: the engine then takes their glow from the reference's emittance region, which
	/// a model we attach has none of, so it would stay dark. Switch it to the mesh's own emissive and drive the multiple by the hour ourselves.
	void Controller::PrepareGlow(Item& a_item)
	{
		a_item.glowProps.clear();
		std::vector<RE::BSLightingShaderProperty*> props;
		CollectLightingProperties(a_item.node.get(), props);
		// The mesh's own emissive multiples, read once: a clone may share its shader properties with the template, and ours scale them.
		auto& bases = _glowBases[a_item.mesh];
		if (bases.size() != props.size()) {
			bases.clear();
			for (auto* prop : props) {
				bases.push_back(prop->emissiveMult > 0.0f ? prop->emissiveMult : 3.0f);
			}
		}
		for (std::size_t i = 0; i < props.size(); ++i) {
			props[i]->SetFlags(RE::BSShaderProperty::EShaderPropertyFlag8::kExternalEmittance, false);
			props[i]->SetFlags(RE::BSShaderProperty::EShaderPropertyFlag8::kOwnEmit, true);
			a_item.glowProps.emplace_back(props[i], bases[i]);
		}
		const float scale = _glowFactor * Settings::Get().glowIntensity;
		for (auto& [prop, base] : a_item.glowProps) {
			prop->emissiveMult = base * scale;
		}
	}

	/// A model's root node is a BSFadeNode, and the engine fades it by the distance to the camera with settings its own reference loading
	/// sets up (a fade of 500 to 1000 units). A clone attached by the plugin never gets that setup and starts at currentFade 0: fully
	/// transparent close to the camera, solid farther out, which hid every copy inside the square around the player (Whiterun, 2026-10-14).
	/// Make the node opaque; the values of the first few are logged.
	void Controller::ForceFadeIn(Item& a_item)
	{
		auto* fade = a_item.node ? a_item.node->AsFadeNode() : nullptr;
		if (!fade) {
			return;
		}
		auto& rd = fade->GetRuntimeData();
		if (_fadeLogs < 8) {
			++_fadeLogs;
			logger::info("Fade node of {}: currentFade={:.3f} unk128={:.3f} unk12C={:.3f} unk140={:.3f} unk14C={:.3f} unk150={:#x}", _meshes[a_item.mesh], rd.currentFade, rd.unk128, rd.unk12C, rd.unk140, rd.unk14C, rd.unk150);
		}
		rd.currentFade = 1.0f;
	}

	/// The water copies are plain lit sheets: scrolling their material's texture offset (the same for every sheet, so neighbours line up)
	/// is the only animation they get, since the engine never updates the controllers of a model a plugin attaches.
	void Controller::PrepareScroll(Item& a_item)
	{
		a_item.scrollProps.clear();
		std::string path = _meshes[a_item.mesh];
		std::ranges::transform(path, path.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
		if (path.find("watercopy") == std::string::npos) {
			return;
		}
		std::vector<RE::BSLightingShaderProperty*> props;
		CollectLightingProperties(a_item.node.get(), props);
		for (auto* prop : props) {
			if (prop && prop->material) {
				a_item.scrollProps.push_back(prop);
			}
		}
		if (!a_item.scrollProps.empty()) {
			++_waterShown;
			_waterOpacityDirty = true;  // a newly drawn sheet gets the current opacity
		}
	}

	void Controller::ScrollWater()
	{
		const auto& s = Settings::Get();
		const float t = Seconds();
		// The generator lays each water cell's texture with U pointing downstream; a texture coordinate offset that falls moves the
		// pattern toward +U, so the water flows with the river (V stays put).
		const float u = -std::fmod(t * s.waterScrollSpeed, 1.0f);
		const float v = 0.0f;
		const bool  scroll = s.animateWater;
		const float opacity = s.waterOpacity;
		const bool  applyOpacity = _waterOpacityDirty.exchange(false);
		for (auto i : _shown) {
			for (auto* prop : _items[i].scrollProps) {
				if (!prop || !prop->material) {
					continue;
				}
				if (scroll) {
					prop->material->texCoordOffset[0] = RE::NiPoint2(u, v);
					prop->material->texCoordOffset[1] = RE::NiPoint2(u, v);
				}
				if (applyOpacity) {
					// The mesh's own opacity is read once per material (clones share it); the setting multiplies it.
					const auto base = _waterAlphaBase.try_emplace(prop->material, prop->QMaterialAlpha()).first->second;
					prop->SetMaterialAlpha(std::clamp(base * opacity, 0.0f, 1.0f));
				}
			}
		}
	}

	void Controller::ApplyGlow()
	{
		const float scale = _glowFactor * Settings::Get().glowIntensity;
		for (auto i : _shown) {
			auto& item = _items[i];
			if (!item.glow || !item.node) {
				continue;
			}
			for (auto& [prop, base] : item.glowProps) {
				prop->emissiveMult = base * scale;
			}
		}
	}

	float Controller::Seconds() const
	{
		return std::chrono::duration<float>(std::chrono::steady_clock::now() - _epoch).count();
	}

	void Controller::Animate()
	{
		const float t = Seconds();
		RE::NiUpdateData update{ t, RE::NiUpdateData::Flag::kNone };
		++_animTick;
		if (Settings::Get().verboseLog && (_animTick == 1 || _animTick % 500 == 0)) {
			logger::info("Animate tick {}: {} drawn, {} animated, t={:.2f}", _animTick, _shown.size(), _animatedShown.load(), t);
		}
		const bool probe = Settings::Get().verboseLog && (_animTick % 150 == 3);
		std::unordered_set<std::uint32_t> probed;
		for (auto i : _shown) {
			auto& item = _items[i];
			if (item.controllers.empty() || !item.node) {
				continue;
			}
			// The scene graph's own update pass; it left every controller of a clone untouched (start / last time never set,
			// 2026-10-11 log), so a controller manager (windmill blades, water wheels: they animate through sequences) is also
			// ticked itself. Plain controllers are not: calling those directly crashed in
			// BSLightingShaderPropertyFloatController::Update on cloned models (crash 2026-10-08).
			if (Settings::Get().driveSequences) {
				DriveSequences(item.controllers, item.node.get(), t);
			}
			item.node->Update(update);
			if (Settings::Get().tickManagers) {
				for (auto* ctl : item.controllers) {
					if (auto* mgr = netimmerse_cast<RE::NiControllerManager*>(ctl)) {
						mgr->Update(t);
					}
				}
			}
			if (probe && probed.size() < 12 && probed.insert(item.mesh).second) {
				logger::info("animprobe tick {} t={:.2f} {}", _animTick, t, _meshes[item.mesh]);
				for (auto* ctl : item.controllers) {
					logger::info("  {} flags={:#x} target={} last={:.2f} start={:.2f} scaled={:.2f}", ctl->GetRTTI() ? ctl->GetRTTI()->GetName() : "?", static_cast<unsigned>(ctl->flags.underlying()), ctl->target ? "set" : "NULL", ctl->lastTime, ctl->startTime, ctl->scaledTime);
					if (auto* mgr = netimmerse_cast<RE::NiControllerManager*>(ctl)) {
						for (auto& seq : mgr->sequenceArray) {
							if (seq) {
								logger::info("    seq '{}' state={} offset={:.2f} start={:.2f} last={:.2f} lastScaled={:.2f} freq={:.2f} cycle={}", seq->name.c_str(), static_cast<int>(seq->state.get()), seq->offset,
									seq->startTime, seq->lastTime, seq->lastScaledTime, seq->frequency, static_cast<int>(seq->cycleType.get()));
							}
						}
					}
				}
			}
		}
	}

	void Controller::HideAll()
	{
		for (auto i : _shown) {
			Hide(_items[i]);
		}
		_shown.clear();
	}

	void Controller::Hide(Item& a_item)
	{
		if (!a_item.controllers.empty()) {
			a_item.controllers.clear();
			if (_animatedShown > 0) {
				--_animatedShown;
			}
		}
		if (!a_item.scrollProps.empty()) {
			a_item.scrollProps.clear();
			if (_waterShown > 0) {
				--_waterShown;
			}
		}
		a_item.glowProps.clear();
		if (a_item.node) {
			if (a_item.node->parent) {
				a_item.node->parent->DetachChild(a_item.node.get());
			}
			a_item.node.reset();
		}
	}

	void Controller::Update()
	{
		struct CountCopies
		{
			Controller& c;
			~CountCopies()
			{
				std::size_t n = 0, g = 0;
				for (auto i : c._shown) {
					n += c._items[i].copy ? 1 : 0;
					g += c._items[i].glow ? 1 : 0;
				}
				c._copiesShown = n;
				c._glowShown = g;
				if (Settings::Get().verboseLog && ++c._updateCount % 10 == 0) {
					std::size_t kids = 0;
					if (c._root) {
						for (auto& child : c._root->GetChildren()) {
							kids += child ? 1 : 0;
						}
					}
					for (auto i : c._shown) {
						const auto& it = c._items[i];
						if (it.copy && it.node) {
							const auto& wb = it.node->worldBound;
							logger::info("  sample copy {}: flags {:#x} culled={} bound=({:.0f},{:.0f},{:.0f} r={:.0f}) pos=({:.0f},{:.0f},{:.0f}) parent {}", c._meshes[it.mesh],
								static_cast<unsigned>(it.node->GetFlags().underlying()), it.node->GetAppCulled(), wb.center.x, wb.center.y, wb.center.z, wb.radius,
								it.pos.x, it.pos.y, it.pos.z, it.node->parent ? it.node->parent->name.c_str() : "none");
							break;
						}
					}
					logger::info("Update #{}: {} drawn ({} copies, {} glow windows), root {} with {} children, flags {:#x}, parent {}", c._updateCount, c._shown.size(), n, g,
						c._root ? "present" : "ABSENT", kids, c._root ? static_cast<unsigned>(c._root->GetFlags().underlying()) : 0u,
						c._root && c._root->parent ? c._root->parent->name.c_str() : "none");
				}
			}
		} countCopies{ *this };
		const auto& settings = Settings::Get();
		if (_refresh.exchange(false)) {
			// Hide now, draw again on the next update: detaching and re-attaching in the same pass left the objects around the player
			// invisible until the next cell change (Redraw now, 2026-10-11).
			HideAll();
			// ... and with a new root too, like after a cell change (entering and leaving a building brought the objects back, a plain
			// hide and draw did not).
			if (_root && _root->parent) {
				_root->parent->DetachChild(_root.get());
			}
			_root.reset();
			_holdUntil = std::chrono::steady_clock::now() + std::chrono::seconds(3);
			return;
		}
		if (std::chrono::steady_clock::now() < _holdUntil) {
			return;
		}
		auto*       player = RE::PlayerCharacter::GetSingleton();
		auto*       world = player ? player->GetWorldspace() : nullptr;
		if (!_natives.empty() && player && player->Is3DLoaded()) {
			UpdateNative();
		}
		if (_glowCount > 0) {
			if (auto* calendar = RE::Calendar::GetSingleton()) {
				_glowFactor = GlowAmount(calendar->GetHour(), settings);
			}
		}

		// Which entries can be visible: the current worldspace, plus its parent's when it uses the parent's LOD
		// (Whiterun's city space shows Tamriel's LOD, so Tamriel's dynamic LOD belongs there too).
		std::vector<const std::vector<std::size_t>*> lists;
		if ((settings.enabled || settings.gridObjects || settings.undersides || settings.parentCopies) && world) {
			if (auto it = _byWorld.find(world->GetFormID()); it != _byWorld.end()) {
				lists.push_back(&it->second);
			}
			if (world->parentWorld && world->parentUseFlags.all(RE::TESWorldSpace::ParentUseFlag::kUseLODData)) {
				if (auto it = _byWorld.find(world->parentWorld->GetFormID()); it != _byWorld.end()) {
					lists.push_back(&it->second);
				}
			}
		}

		// Hide what shouldn't be shown any more (or everything, in interiors / other worldspaces).
		const auto pos = player ? player->GetPosition() : RE::NiPoint3{};
		const auto pcx = CellOf(pos.x), pcy = CellOf(pos.y);
		const auto half = LoadedGridHalf();
		const RE::FormID playerWorld = world ? world->GetFormID() : 0;
		std::unordered_set<RE::FormID> activeWorlds;
		for (auto* list : lists) {
			if (!list->empty()) {
				activeWorlds.insert(_items[list->front()].world);
			}
		}

		std::vector<std::size_t> stillShown;
		stillShown.reserve(_shown.size());
		for (auto i : _shown) {
			auto& item = _items[i];
			if (activeWorlds.contains(item.world) && WantShown(item, pos, pcx, pcy, half, playerWorld)) {
				stillShown.push_back(i);
			} else {
				Hide(item);
				if (settings.verboseLog) {
					logger::info("hide {:08X}", item.ref);
				}
			}
		}
		_shown = std::move(stillShown);
		_playerCellX = pcx;
		_playerCellY = pcy;
		if (_glowCount > 0) {
			ApplyGlow();
		}

		// Show newly wanted ones, nearest first: when the cap is reached it is the farthest that are left out, never the ones next to the
		// player (the list is in FormID order, so cutting it off in order dropped whole areas, the nearby water planes among them).
		std::vector<std::pair<float, std::size_t>> wanted;
		std::size_t glowInLists = 0, glowWanted = 0;
		for (auto* list : lists) {
			for (auto i : *list) {
				auto& item = _items[i];
				glowInLists += item.glow ? 1 : 0;
				if (item.node || !WantShown(item, pos, pcx, pcy, half, playerWorld)) {
					continue;
				}
				glowWanted += item.glow ? 1 : 0;
				const float dx = item.pos.x - pos.x, dy = item.pos.y - pos.y;
				wanted.emplace_back(dx * dx + dy * dy, i);
			}
		}
		// With the verbose log: one line per cell change for the window glow, so a report of "no windows from inside a city" says where they were lost.
		if (settings.verboseLog && _glowCount > 0 && (pcx != _glowLogCellX || pcy != _glowLogCellY || playerWorld != _glowLogWorld)) {
			_glowLogCellX = pcx;
			_glowLogCellY = pcy;
			_glowLogWorld = playerWorld;
			logger::info("Glow: world {:08X} cell {},{}: {} world lists, {} glow windows in them, {} wanted now (not yet drawn), {} drawn, glow {:.0f}%, {} objects shown of {} allowed",
				playerWorld, pcx, pcy, lists.size(), glowInLists, glowWanted, _glowShown.load(), _glowFactor * 100.0f, _shown.size(), settings.maxShown);
		}
		std::ranges::sort(wanted);
		for (const auto& [distance, i] : wanted) {
			auto& item = _items[i];
			if (_shown.size() >= settings.maxShown) {
				if (!_capWarned) {
					logger::warn("Dynamic LOD: reached iMaxShown ({}), the {} farthest objects wanted are not drawn; raise it in the menu or AnvilLOD.ini", settings.maxShown, wanted.size());
					_capWarned = true;
				}
				return;
			}
			Show(item);
			if (item.node) {
				_shown.push_back(i);
				if (settings.verboseLog) {
					logger::info("show {:08X} {}", item.ref, _meshes[item.mesh]);
				}
			}
		}
	}
}
