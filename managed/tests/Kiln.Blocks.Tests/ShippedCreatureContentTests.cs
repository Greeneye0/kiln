// SPDX-License-Identifier: MIT
// A shipped creature mod's data, as its 0.2.0-dev.32 cook wrote it (the War Horse, kiln-warhorse): newer checks must not refuse what an older
// cook made. Its graph has no slotJoints or jointCount, its model bounds are objects, its walk is a direction blend, and its attacks take their
// length from clips.json. Compiled as a game client does (off the tick thread).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class ShippedCreatureContentTests : IDisposable
{
    private const string Mod = "kiln-warhorse";
    private readonly NpcFixtureScope _npc = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-shipped-creature-" + Guid.NewGuid().ToString("N"));

    public ShippedCreatureContentTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
        Directory.CreateDirectory(Path.Combine(_root, "assets", "cooked"));
        Directory.CreateDirectory(Path.Combine(_root, "models"));
        File.WriteAllBytes(Path.Combine(_root, "models", "warhorse.glb"), []);
        File.WriteAllText(Cooked("warhorse-moves.warhorse-body.graph.json"), Graph);
        File.WriteAllText(Cooked("models_warhorse.model.json"), Model);
        File.WriteAllText(Cooked("clips.json"), Clips);
    }

    public void Dispose()
    {
        _npc.Dispose();
        Directory.Delete(_root, true);
    }

    private string Cooked(string file) => Path.Combine(_root, "assets", "cooked", file);

    [Fact]
    public void The_war_horse_compiles_from_its_shipped_cook()
    {
        var doc = JsonNode.Parse(Blocks)!;
        var mod = new ModBlocks(Mod, 1) { ManifestClients = "mod", BootDirectory = _root };
        // as the loader does: each block of the file is a handle its creature names
        foreach (var (name, node) in doc["animations"]!.AsObject())
            mod.Handles[name] = Compiler.Lower(mod, name, BlockJson.Parse<AnimationBlock>(node!.ToJsonString())).Handle;
        foreach (var (name, node) in doc["bodies"]!.AsObject())
            mod.Handles[name] = Compiler.Lower(mod, name, BlockJson.Parse<BodyBlock>(node!.ToJsonString())).Handle;
        var (handle, low, _) = Compiler.Lower(mod, "war-horse", BlockJson.Parse<CreatureBlock>(doc["creatures"]!["war-horse"]!.ToJsonString()));

        Assert.IsType<CreatureHandle>(handle);
        Assert.Empty(low.Tolerated);
        // each attack plays its own once-state and lasts as long as that clip: the cook's .once key is the one Kiln reads
        var lengths = low.Json["sequences"]!.AsArray().ToDictionary(s => (string)s!["name"]!, s => (double)s!["fields"]!["length"]!);
        Assert.Equal(2.5833333333333335, lengths[$"{Mod}.war-horse.rearing-strike"], 12);
        Assert.Equal(1.5833333333333333, lengths[$"{Mod}.war-horse.buck-kick"], 12);
        var bounds = low.Json["templates"]![0]!["fields"]!.AsObject();
        Assert.Equal(2.2077950571692955, (double)bounds["Enemy01BehaviorState.defaultLocalBoundingBoxMax.y"]!, 12);
        Assert.Equal(-0.9930836902388342, (double)bounds["Enemy01BehaviorState.defaultLocalBoundingBoxMin.z"]!, 12);
    }

    private const string Blocks = """
        {
          "format": 1,
          "comment": "The war horse: one glTF (models/warhorse.glb) is both its body and its clips. Clips are 60 fps, in place; the AI moves it.",
          "animations": {
            "warhorse-moves": {
              "clips": "models/warhorse.glb",
              "idle": "idle",
              "idleCombat": "alert",
              "walk": {
                "blend": {
                  "input": "moveDirection",
                  "clips": {
                    "0": "walk",
                    "-180": "walk_back",
                    "180": "walk_back"
                  },
                  "circular": true
                }
              },
              "run": "canter",
              "sprint": "gallop",
              "fall": {
                "clip": "fall",
                "loop": true
              },
              "dead": "death",
              "hit": "hit",
              "stagger": "hit",
              "states": {
                "rear": {
                  "clip": "rear",
                  "loop": false
                },
                "kick": {
                  "clip": "kick",
                  "loop": false
                },
                "trot": {
                  "clip": "trot",
                  "loop": true
                }
              }
            }
          },
          "bodies": {
            "warhorse-body": {
              "model": "models/warhorse.glb",
              "slots": {
                "Head": "skull",
                "Pelvis": "spine_002"
              },
              "size": {
                "radius": 0.9,
                "height": 2.2
              },
              "colliders": [
                {
                  "shape": "capsule",
                  "radius": 0.65,
                  "height": 2.2
                }
              ]
            }
          },
          "creatures": {
            "war-horse": {
              "name": "War Horse",
              "body": "warhorse-body",
              "animation": "warhorse-moves",
              "ai": {
                "like": "vukah",
                "faction": "PlayerAlly",
                "sight": 20,
                "aggro": 10
              },
              "behaviour": {
                "attacks": [
                  {
                    "name": "rearing-strike",
                    "plays": "rear",
                    "range": 2.8,
                    "hitAt": 1.45,
                    "cooldown": 7,
                    "angle": 90,
                    "onHit": [
                      {
                        "damage": {
                          "blunt": 45
                        },
                        "knockback": "big"
                      }
                    ]
                  },
                  {
                    "name": "buck-kick",
                    "plays": "kick",
                    "range": 2.6,
                    "hitAt": 0.55,
                    "cooldown": 4,
                    "angle": 359,
                    "onHit": [
                      {
                        "damage": {
                          "blunt": 30
                        },
                        "knockback": "normal"
                      }
                    ]
                  }
                ]
              },
              "stats": {
                "level": 12
              }
            }
          }
        }
        """;

    private const string Graph = """
        {"states":{"Idle":{"id":"0x1490bed7","guid":"2e701760-3fb1-4e08-b14a-4e012cac15d0","engine":"Idle"},"Walk":{"id":"0x1a8dbbbb","guid":"a26eaa64-1902-496c-bc67-070c87a32303","engine":"Walk"},"Run":{"id":"0x28689701","guid":null,"engine":"Run"},"Sprint":{"id":"0x25369c6d","guid":null,"engine":"Sprint"},"IdleCombat":{"id":"0x5d8fed2b","guid":"3f4d9c3e-9ca3-45aa-8f84-7249920bc26b","engine":"IdleCombat"},"Fall":{"id":"0xdd657be9","guid":"979ffb20-6612-4c72-a443-b7d99cc25688","engine":"Fall"},"Dead":{"id":"0x5e840c07","guid":"7e2728b2-32b2-4481-a470-5d5848409427","engine":"Dead"},"rear":{"id":"0x7c236d3f","guid":"0f0b57a9-59ae-5407-a7ae-adf71c826322","engine":null},"kick":{"id":"0x929cfcf6","guid":"04a304ba-6c4b-5af3-b3e9-db3fe6157aeb","engine":null},"trot":{"id":"0x184c1880","guid":"8b5c78aa-9845-5e1f-a588-7dab727b34fc","engine":null},"Stagger":{"id":"0x9f142e86","guid":"730d999c-c1de-5e04-a476-59dadaba3d9d","engine":null},"Stun":{"id":"0xe5699bcd","guid":"1477d689-8d8c-424c-bb5e-6f4cf42b2ac8","engine":"Stun"}},"entry":"Idle","nested":false,"nodes":69,"floatInputs":["0x28bb2ff6"],"overlays":{"hit":"0xc6b6f9d4"},"slots":{"Head":59,"Pelvis":63},"warnings":[],"format":1,"tool":"animcook","guid":"043195a1-43b3-5026-baa2-2c74e68b41b1","skeleton":"98dfb31e-670e-5272-b374-59877fc77695","mod":"kiln-warhorse"}
        """;

    private const string Model = """
        {"format":1,"tool":"modelcook","guid":"97cd170b-879f-55eb-b364-636c81b8dc31","name":"models/warhorse","skeleton":"98dfb31e-670e-5272-b374-59877fc77695","joints":[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59,60,61,62,63,64,65,67,68,69,70,71,72,73,74,75,76,77,78,79,80,81],"lods":1,"materials":["8d0e83aa-6a8b-50d2-911c-6b6287b14b40","7289f192-f2b6-5f32-a184-96bb17c831b4","9e32e141-26ba-5651-9bf0-c8e708ad5376","6783329e-9115-5f6e-bcde-18a0420a7f4f","8bb26733-0931-5adf-8ea0-b2897f3f5541","8cb2b899-f535-58c5-9723-fe85b270e4c0","7dbdeae2-72e7-50c8-b0c4-ae53bd1e31a1","fb43e0a2-bcc3-5f83-8957-c77d5e8ba0cc","33804dc4-f09e-508b-ae14-41dc34b47fcd","a045eb14-b0a4-5cfb-8ab0-22b890ebf141"],"boundingBox":{"min":{"x":-0.40999995377822457,"y":-0.002615475794300437,"z":-0.9930836902388342},"max":{"x":0.4099999648094575,"y":2.2077950571692955,"z":1.666840937659553}},"globalScale":1.0,"morphs":[]}
        """;

    private const string Clips = """
        {"format":1,"tool":"animcook","mod":"kiln-warhorse","clips":{"warhorse.idle":{"guid":"866b71d0-f1ec-5e28-81a8-09f819f94937","duration":8.0,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":480,"bytes":80496},"warhorse.walk":{"guid":"fb35d72e-ddd4-58f8-9b1c-086898f467d8","duration":1.6666666666666667,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":100,"bytes":51568},"warhorse.walk_back":{"guid":"f40fc478-6760-526c-9dae-4c7a6473ac88","duration":1.6666666666666667,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":100,"bytes":51168},"warhorse.canter":{"guid":"fb80fe86-f82b-5c3f-982f-096fec62a6b5","duration":0.7,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":42,"bytes":57648},"warhorse.gallop":{"guid":"c14fd88b-2282-5ae2-a9f2-e331e6aa5f55","duration":0.4166666666666667,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":25,"bytes":42784},"warhorse.alert":{"guid":"13f7ac27-26d1-500b-a09f-d046bd62dc65","duration":3.0,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":180,"bytes":49760},"warhorse.fall":{"guid":"59ccee2f-3b00-5056-b3f8-7ab3c965ef5f","duration":1.0,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":60,"bytes":21056},"warhorse.death.once":{"guid":"0663e0b6-6932-5706-a365-9545b3f665b9","duration":3.1666666666666665,"loop":false,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":190,"bytes":74016},"warhorse.rear.once":{"guid":"985c3410-df0a-5fe7-b2b9-4d2f2a814783","duration":2.5833333333333335,"loop":false,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":155,"bytes":94320},"warhorse.kick.once":{"guid":"2965a42d-d347-5ebd-a09b-efb5aa600a4e","duration":1.5833333333333333,"loop":false,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":95,"bytes":80736},"warhorse.trot":{"guid":"e450b51e-af73-58f1-8729-ac78ae38de59","duration":0.8333333333333334,"loop":true,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":50,"bytes":59024},"warhorse.hit.once":{"guid":"f9aada10-b3be-5796-a81c-af335418b47c","duration":0.6666666666666666,"loop":false,"rootMotion":false,"rootRotation":false,"events":false,"skeleton":"98dfb31e-670e-5272-b374-59877fc77695","frames":40,"bytes":26928}}}
        """;
}
